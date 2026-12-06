using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Synchronizes WorldGameObject destruction between host and clients.
    /// When a WGO is destroyed:
    /// - Client sends destruction request to host
    /// - Host broadcasts destruction to all clients
    /// - All clients destroy the WGO locally
    /// </summary>
    public class WGODestructionSync : SyncBehaviour
    {
        public static WGODestructionSync Instance => GetInstance<WGODestructionSync>();

        private static bool isProcessingRemoteDestroy = false;
        private readonly WgoDestroyBurstQueue pendingDestroys = new WgoDestroyBurstQueue();
        // The incarnation each pending local destroy means, taken when the destroy is noted: the
        // object may be removed from the sync's table before its notice is sent.
        private readonly Dictionary<long, uint> pendingIncarnations = new Dictionary<long, uint>();
        private bool unknownIncarnationLogged;
        private readonly List<long> destroyBatchBuffer = new List<long>();
        private bool destroyQueueCapacityLogged, destroySendFailureLogged, drainingDestroys;
        private float retryDestroyAfter;
        private int destroyQueueGeneration;
        private DestroyContext destroyContext;
        // Local destroys the full queue refused, in first-seen order, waiting to
        // move into the queue.
        private readonly WgoDestroySpill destroySpill = new WgoDestroySpill();
        // Set once per fill when a local destroy is lost: the queue and the spill
        // were both full. The resync is requested after both have drained, and the
        // latch stays set until that resync is satisfied.
        private readonly WgoDestroyResyncLatch resyncLatch = new WgoDestroyResyncLatch();
        private bool resyncRequestDue, resyncAwaitsSnapshot;

        // A client logs at most this many refused destroys while sync is on, so
        // a member sending them cannot turn the refusals into a log flood.
        private const int MaxRefusedDestroyWarnings = 8;
        private int refusedDestroyWarnings;

        public static bool IsProcessingRemote => isProcessingRemoteDestroy || WGOStateSync.IsProcessingRemote;

        protected override string LogPrefix => "[WGODestructionSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWGODestroyReceived -= OnWGODestroyReceived;
                SteamP2PManager.Instance.OnWGODestroyReceived += OnWGODestroyReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWGODestroyReceived -= OnWGODestroyReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            refusedDestroyWarnings = 0;
            ClearPendingDestructions();
        }

        protected override void OnSyncDisabled()
        {
            refusedDestroyWarnings = 0;
            ClearPendingDestructions();
        }

        // Enqueue before sending, including the normal immediate path. Only
        // transport-accepted notices leave the queue; failed sends retry under
        // the same world/session proof, never in a later host or campaign.
        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                DrainPendingDestructions();
                MoveSpilledDestroysIntoQueue();
                IssueDeferredResync();
                ReleaseSatisfiedResync();
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.WGODestruction", __hotSection); }
        }

        private void DrainPendingDestructions()
        {
            if (drainingDestroys || !IsSyncEnabled || !IsOnline || pendingDestroys.Count == 0) return;
            DestroyContext context = destroyContext;
            if (context == null || !context.IsCurrent())
            {
                ClearPendingDestructions();
                return;
            }
            if (!ReferenceEquals(SteamP2PManager.Instance, context.Transport)) return;
            float now = Time.realtimeSinceStartup;
            if (now < retryDestroyAfter) return;
            int generation = destroyQueueGeneration;
            // This query may reenter world/session setup. Never reuse its old
            // queue or mutate a replacement queue after it returns.
            if (!context.Transport.TryGetStateReceiverSession(out var session) ||
                !ReferenceEquals(session, context.Session) || generation != destroyQueueGeneration ||
                !ReferenceEquals(context, destroyContext) || !context.IsCurrent()) return;

            int count = pendingDestroys.PeekBatch(
                now, WgoDestroyBurstQueue.MaxSendsPerWindow, destroyBatchBuffer);
            if (count == 0) return;
            drainingDestroys = true;
            int sent = 0;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (!IsDrainCurrent(context, generation)) break;
                    long uid = destroyBatchBuffer[i];
                    if (!pendingIncarnations.TryGetValue(uid, out uint incarnation))
                    {
                        // Never queued without its incarnation; nothing a peer could apply.
                        sent++;
                        continue;
                    }
                    ulong actor = context.Session.LocalActorSteamId;
                    bool accepted = context.Session.Role == ActorOperationSessionRole.Host
                        ? context.Transport.TryBroadcastWGODestroy(uid, incarnation, actor, null,
                            () => IsDrainCurrent(context, generation))
                        : context.Transport.TrySendWGODestroy(uid, incarnation, actor,
                            new CSteamID(context.Session.HostSteamId), () => IsDrainCurrent(context, generation));
                    if (!IsDrainCurrent(context, generation)) break;
                    if (!accepted)
                    {
                        retryDestroyAfter = now + 0.5f;
                        break;
                    }
                    pendingIncarnations.Remove(uid);
                    sent++;
                    // The host learns of this destroy only now, after any wait
                    // in the queue or the spill; its snapshots until then still
                    // list the object, so the snapshot window restarts here. The
                    // hold a spilled notice kept ends with this send.
                    WGOStateSync.Instance?.NoteDestroyed(uid);
                    WGOStateSync.Instance?.ReleaseDestroyGuard(uid);
                }
            }
            catch (Exception ex)
            {
                if (IsDrainCurrent(context, generation))
                {
                    retryDestroyAfter = now + 0.5f;
                    if (!destroySendFailureLogged)
                    {
                        destroySendFailureLogged = true;
                        CoopMod.Logger.LogWarning($"{LogPrefix} Destroy send failed; keeping pending notices: {ex.Message}");
                    }
                }
            }
            finally
            {
                if (IsDrainCurrent(context, generation))
                {
                    pendingDestroys.CommitBatch(sent, now);
                    destroyBatchBuffer.Clear();
                    if (sent > 0) destroySendFailureLogged = false;
                    if (pendingDestroys.Count < WgoDestroyBurstQueue.MaxPendingDestroys)
                        destroyQueueCapacityLogged = false;
                }
                else if (generation == destroyQueueGeneration)
                    ClearPendingDestructions();
                drainingDestroys = false;
            }
        }

        private bool IsDrainCurrent(DestroyContext context, int generation) =>
            IsSyncEnabled && IsOnline && generation == destroyQueueGeneration &&
            ReferenceEquals(context, destroyContext) &&
            ReferenceEquals(SteamP2PManager.Instance, context.Transport) && context.IsCurrent();

        public void OnLocalWGODestroyed(long uniqueId)
        {
            if (!IsSyncEnabled || !IsOnline || IsProcessingRemote || GlobalRemoteApplyActive || uniqueId <= 0) return;
            if (!EnsureDestroyContext()) return;
            // A notice names the incarnation of the object it ends. One this machine does not hold
            // cannot be named, so it is not sent; the peers keep the object until their next snapshot.
            if (!(WGOStateSync.Instance?.TryGetIncarnation(uniqueId, out uint incarnation) ?? false) ||
                incarnation == 0U)
            {
                if (!unknownIncarnationLogged)
                {
                    unknownIncarnationLogged = true;
                    CoopMod.Logger.LogWarning($"{LogPrefix} Destroy of uid={uniqueId} not sent: no incarnation is known for it");
                }
                return;
            }
            pendingIncarnations[uniqueId] = incarnation;
            // Nothing may overtake a spilled notice, so while the spill holds
            // any, new arrivals join it. Otherwise the queue takes the notice
            // when it has room.
            if (destroySpill.Count == 0 &&
                pendingDestroys.Submit(uniqueId, Time.realtimeSinceStartup, forceQueue: true) !=
                    WgoDestroyBurstAdmission.CapacityRefused)
            {
                DrainPendingDestructions();
                return;
            }
            OnDestroyRefused(uniqueId);
        }

        // The queue is full, so this notice waits in the spill, which keeps first-seen
        // order. Its guard is held until the notice is sent. Only a notice refused
        // while the spill is full too is lost: it is recorded in the local deletion
        // history, and one resync is latched per fill. Only this machine's own
        // destroys reach here; a peer's frame never does.
        private void OnDestroyRefused(long uniqueId)
        {
            LogQueueFullOnce(uniqueId);
            switch (destroySpill.TryAdd(uniqueId))
            {
                case WgoDestroySpill.Admission.Added:
                    WGOStateSync.Instance?.HoldDestroyGuard(uniqueId);
                    return;
                case WgoDestroySpill.Admission.Coalesced:
                    return;
            }

            pendingIncarnations.Remove(uniqueId);
            WGOStateSync.Instance?.NoteDestroyed(uniqueId);
            if (resyncLatch.TryLatch()) resyncRequestDue = true;
        }

        // Spilled notices enter the queue in first-seen order as room frees.
        private void MoveSpilledDestroysIntoQueue()
        {
            if (destroySpill.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            while (destroySpill.Count > 0 &&
                   pendingDestroys.Count < WgoDestroyBurstQueue.MaxPendingDestroys &&
                   destroySpill.TryTakeOldest(out long uniqueId))
                pendingDestroys.Submit(uniqueId, now, forceQueue: true);
        }

        // The resync is requested only once the queue and the spill have drained,
        // so the snapshot the host sends follows every notice this machine still
        // owes. A host answers with its own capture, so it does not wait for one.
        private void IssueDeferredResync()
        {
            if (!resyncRequestDue || pendingDestroys.Count > 0 || destroySpill.Count > 0) return;
            if (WGOStateSync.Instance?.RequestResyncAfterDestroyOverflow() == true)
            {
                resyncRequestDue = false;
                resyncAwaitsSnapshot = true;
                return;
            }

            // A member whose state is not current yet keeps the request due.
            if (IsHost) resyncRequestDue = false;
        }

        // A member's latch clears when a full snapshot newer than its request
        // applies. A host's clears once its own resync has been issued.
        private void ReleaseSatisfiedResync()
        {
            if (!resyncLatch.IsLatched || resyncRequestDue) return;
            bool satisfied = !resyncAwaitsSnapshot ||
                (WGOStateSync.Instance != null && !WGOStateSync.Instance.NeedsAuthoritativeFullSnapshot);
            if (satisfied && resyncLatch.TryClear())
                resyncAwaitsSnapshot = false;
        }

        private bool EnsureDestroyContext()
        {
            if (destroyContext != null && !destroyContext.IsCurrent()) ClearPendingDestructions();
            if (destroyContext != null) return true;
            var candidate = new DestroyContext();
            int generation = destroyQueueGeneration;
            if (candidate.Transport == null ||
                !candidate.Transport.TryGetStateReceiverSession(out candidate.Session))
                return false;
            candidate.WorldGenerationId = candidate.Transport.ActiveWorldGenerationId;
            if (generation != destroyQueueGeneration ||
                candidate.WorldGenerationId == 0UL || !candidate.IsCurrent()) return false;
            destroyContext = candidate;
            return true;
        }

        private sealed class DestroyContext
        {
            internal readonly SteamP2PManager Transport = SteamP2PManager.Instance;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal readonly MainGame Game = MainGame.me;
            private readonly GameSave save = MainGame.me?.save;
            private readonly Transform root = MainGame.me?.world_root;
            internal readonly WorldGameObject Player = MainGame.me?.player;
            private readonly object worldLifetime = DungeonFloorCallbacks.GetWorldLifetimeToken();
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            internal readonly bool Host = OnlineCoopManager.Instance?.IsHost == true;
            internal bool IsCurrent() =>
                Game != null && MainGame.game_started && save != null && root != null &&
                ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, save) &&
                ReferenceEquals(Game.world_root, root) &&
                ReferenceEquals(DungeonFloorCallbacks.GetWorldLifetimeToken(), worldLifetime) &&
                online != null && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                online.IsOnlineCoopEnabled && online.IsHost == Host && Session != null &&
                Session.Role == (Host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                Transport != null && (SteamP2PManager.Instance == null ||
                    ReferenceEquals(SteamP2PManager.Instance, Transport)) &&
                WorldGenerationId != 0UL &&
                Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId) &&
                Transport.IsStateReceiverSessionBound(Session);
        }

        // One warning per fill, not per refusal: a saturated burst would
        // otherwise log once for every object the script removes.
        private void LogQueueFullOnce(long uniqueId)
        {
            if (destroyQueueCapacityLogged) return;
            destroyQueueCapacityLogged = true;
            CoopMod.Logger.LogWarning($"{LogPrefix} Destroy burst queue full at {WgoDestroyBurstQueue.MaxPendingDestroys} pending uids; latest uid={uniqueId} spilled");
        }

        // A backlog belongs to the session that produced it. Once sync is off,
        // or a different session starts, those tombstones must not be replayed
        // into a world the peers have not resynchronized to.
        private void ClearPendingDestructions()
        {
            destroyQueueGeneration++;
            destroyContext = null;
            retryDestroyAfter = 0f;
            destroySendFailureLogged = false;
            pendingDestroys.Clear();
            destroySpill.Clear();
            WGOStateSync.Instance?.ClearDestroyGuardHolds();
            destroyBatchBuffer.Clear();
            pendingIncarnations.Clear();
            destroyQueueCapacityLogged = false;
            resyncLatch.TryClear();
            resyncRequestDue = false;
            resyncAwaitsSnapshot = false;
            // The host's observation of members' edits is budgeted per sync
            // session as well.
            MemberWorldEditObserver.Reset();
        }

        private void OnWGODestroyReceived(CSteamID senderID, long uniqueId, uint incarnation, ulong actorSteamId)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;

            // Keep the proof which admits this packet through world lookup,
            // observer callbacks and the native destroy. A fresh session
            // query in the local apply could move an admitted packet into a
            // replacement world after a callback.
            if (!TryCaptureDestroyContext(out DestroyContext context))
            {
                if (!IsHost) LogRefusedDestroy(senderID, "no admitted session");
                return;
            }

            // Members send their destroys to the host and only the host
            // broadcasts them, so a client applies a destroy only from its bound
            // session's host. The host takes a member's destroy only when the
            // member is the admitted actor it names and the incarnation is the
            // one the host holds, and it rebroadcasts that destroy to everyone else.
            if (!context.Host && !IsFromSessionHost(senderID, context.Session))
            {
                LogRefusedDestroy(senderID, "not this session's host");
                return;
            }
            if (context.Host
                ? !IsAdmittedMemberDestroy(senderID, uniqueId, incarnation, actorSteamId, context)
                : !IsAdmittedActor(actorSteamId, context))
            {
                LogRefusedDestroy(senderID, "not an admitted member's destroy of the held incarnation");
                return;
            }

            // A destroy that names an older incarnation than this machine holds ends an object
            // a newer creation replaced. It changes nothing and is not relayed.
            if (IsStaleDestroy(uniqueId, incarnation)) return;

            if (!IsCurrentReceiveContext(context)) return;
            CoopMod.Logger.LogDebug($"{LogPrefix} Received destroy for {uniqueId} from {senderID}");

            // Logging can invoke listeners. Close this callback boundary with
            // the exact active manager/session before relaying the packet.
            if (!IsCurrentReceiveContext(context)) return;
            if (context.Host)
            {
                context.Transport.BroadcastWGODestroy(uniqueId, incarnation, actorSteamId, senderID);
                CoopMod.Logger.LogDebug($"{LogPrefix} Host re-broadcasting destroy: {uniqueId}");
            }
            else
            {
                WGOStateSync.Instance?.NoteIncarnation(uniqueId, incarnation);
            }

            if (!IsCurrentReceiveContext(context)) return;
            DestroyWGOLocally(uniqueId, senderID, context);
        }

        // A member's destroy: the member is the actor it names, is admitted to this session, and
        // the host holds exactly this incarnation for the object. Anything else changes nothing.
        private static bool IsAdmittedMemberDestroy(CSteamID senderID, long uniqueId, uint incarnation,
            ulong actorSteamId, DestroyContext context)
        {
            if (actorSteamId != senderID.m_SteamID || !IsAdmittedPeer(senderID, context)) return false;
            var sync = WGOStateSync.Instance;
            return sync != null && sync.TryGetIncarnation(uniqueId, out uint held) && held == incarnation;
        }

        // A relayed destroy's actor is the host or an admitted member of this session.
        private static bool IsAdmittedActor(ulong actorSteamId, DestroyContext context)
        {
            if (actorSteamId == 0UL || context?.Session == null) return false;
            if (actorSteamId == context.Session.HostSteamId) return true;
            CSteamID[] admitted = context.Transport?.GetCurrentAdmittedRemotePeers();
            if (admitted == null) return false;
            for (int i = 0; i < admitted.Length; i++)
                if (admitted[i].m_SteamID == actorSteamId) return true;
            return false;
        }

        private static bool IsAdmittedPeer(CSteamID senderID, DestroyContext context)
        {
            CSteamID[] admitted = context.Transport?.GetCurrentAdmittedRemotePeers();
            if (admitted == null) return false;
            for (int i = 0; i < admitted.Length; i++)
                if (admitted[i].m_SteamID == senderID.m_SteamID) return true;
            return false;
        }

        private static bool IsStaleDestroy(long uniqueId, uint incarnation)
        {
            var sync = WGOStateSync.Instance;
            return sync != null && sync.TryGetIncarnation(uniqueId, out uint held) && incarnation < held;
        }

        private void LogRefusedDestroy(CSteamID senderID, string reason)
        {
            if (refusedDestroyWarnings < MaxRefusedDestroyWarnings)
            {
                refusedDestroyWarnings++;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused a destroy from {senderID}: {reason}");
            }
        }

        private static bool TryCaptureDestroyContext(out DestroyContext context)
        {
            context = null;
            var candidate = new DestroyContext();
            if (candidate.Transport == null ||
                !candidate.Transport.TryGetStateReceiverSession(out candidate.Session))
                return false;
            candidate.WorldGenerationId = candidate.Transport.ActiveWorldGenerationId;
            if (!candidate.IsCurrent()) return false;
            context = candidate;
            return true;
        }

        private static bool IsFromSessionHost(
            CSteamID senderID, ActorOperationSessionBinding session) =>
            session != null &&
            session.Role == ActorOperationSessionRole.Client &&
            session.HostSteamId != 0UL &&
            session.HostSteamId == senderID.m_SteamID;

        private static bool IsCurrentReceiveContext(DestroyContext context) =>
            context != null && ReferenceEquals(SteamP2PManager.Instance, context.Transport) &&
            context.IsCurrent();

        private void DestroyWGOLocally(
            long uniqueId, CSteamID senderID, DestroyContext context)
        {
            bool previousRemoteDestroy = isProcessingRemoteDestroy;
            try
            {
                isProcessingRemoteDestroy = true;

                if (!IsCurrentReceiveContext(context))
                    return;
                if (context.Game == null)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} MainGame.me is null, cannot destroy WGO");
                    return;
                }

                WGORegistry registry = WGORegistry.Instance;
                var worldObjects = registry?.SnapshotAll() ?? context.Game.GetListOfWorldObjects();
                if (!IsCurrentReceiveContext(context)) return;
                if (worldObjects == null)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} World objects list is null");
                    return;
                }

                WorldGameObject target = null;
                for (int i = 0; i < worldObjects.Count; i++)
                {
                    WorldGameObject wgo = worldObjects[i];
                    if (wgo != null && wgo.unique_id == uniqueId)
                    {
                        target = wgo;
                        break;
                    }
                }

                // The world query may run a callback. Prove its exact target
                // and the admitted session/world before invoking the observer.
                if (!IsCurrentDestroyTarget(
                        context, registry, worldObjects, uniqueId, target))
                    return;

                // DestroyMe unregisters the WGO and mutates WGORegistry's cached
                // snapshot. Resolve first and destroy after enumeration has ended.
                if (target != null && !target.is_player && target != MainGame.me.player)
                {
                    CoopMod.Logger.LogDebug($"{LogPrefix} Destroying WGO locally: {target.obj_id} (uid: {uniqueId})");
                    // A member's destroy is still applied on the host; the host
                    // only notes one outside the member's reach (product
                    // decision of 2026-10-28: observe first).
                    if (context.Host)
                        MemberWorldEditObserver.ObserveDestroy(senderID, target);

                    // Zone/avatar reads and the observer's logger are callback
                    // boundaries. Revalidate after all of them and immediately
                    // before entering the native destroy window.
                    if (!IsCurrentDestroyTarget(
                            context, registry, worldObjects, uniqueId, target,
                            refreshWorldObjects: true))
                        return;

                    // Vanilla's DestroyMe() reruns the destroyed object's
                    // inventory drop cascade. The destruction initiator already
                    // spawned and broadcast those drops, so the replica keeps a
                    // remote-destroy window open around this call: drop spawns
                    // inside it are skipped instead of becoming a second
                    // collectible copy, and any survivor stays off the network.
                    CombatSync.PushRemoteDestroyApplication();
                    try
                    {
                        target.DestroyMe();
                    }
                    finally
                    {
                        CombatSync.PopRemoteDestroyApplication();
                    }
                }
                else if (target == null)
                {
                    if (!IsCurrentReceiveContext(context)) return;
                    // A destroy that arrives before its object exists here still
                    // keeps a snapshot in flight from creating that object.
                    WGOStateSync.Instance?.NoteDestroyed(uniqueId);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Error destroying WGO {uniqueId}: {ex.Message}");
            }
            finally
            {
                isProcessingRemoteDestroy = previousRemoteDestroy;
            }
        }

        private static bool IsCurrentDestroyTarget(
            DestroyContext context, WGORegistry registry,
            List<WorldGameObject> worldObjects, long uniqueId,
            WorldGameObject target, bool refreshWorldObjects = false)
        {
            if (!IsCurrentReceiveContext(context) ||
                !ReferenceEquals(MainGame.me, context.Game) ||
                !ReferenceEquals(context.Game?.player, context.Player) ||
                !ReferenceEquals(WGORegistry.Instance, registry))
                return false;

            if (refreshWorldObjects)
            {
                try
                {
                    worldObjects = registry?.SnapshotAll() ??
                        context.Game.GetListOfWorldObjects();
                }
                catch (Exception)
                {
                    return false;
                }
                // The refresh itself can invoke callbacks. Close it with the
                // same admitted world/session proof and passive identity checks.
                if (!IsCurrentReceiveContext(context) ||
                    !ReferenceEquals(MainGame.me, context.Game) ||
                    !ReferenceEquals(context.Game?.player, context.Player) ||
                    !ReferenceEquals(WGORegistry.Instance, registry))
                    return false;
            }

            if (registry != null)
            {
                if (target == null)
                {
                    if (!registry.IsCurrentSnapshot(worldObjects)) return false;
                    for (int i = 0; i < worldObjects.Count; i++)
                    {
                        WorldGameObject candidate = worldObjects[i];
                        if (candidate != null && candidate.unique_id == uniqueId)
                            return false;
                    }
                    return true;
                }
                return target.unique_id == uniqueId && !target.is_player &&
                    !ReferenceEquals(target, context.Player) &&
                    registry.IsCurrentRegistration(target, uniqueId);
            }

            if (worldObjects == null) return false;
            for (int i = 0; i < worldObjects.Count; i++)
            {
                WorldGameObject candidate = worldObjects[i];
                if (candidate == null || candidate.unique_id != uniqueId) continue;
                return target != null && ReferenceEquals(candidate, target) &&
                    !candidate.is_player && !ReferenceEquals(candidate, context.Player);
            }
            return target == null;
        }
    }
}
