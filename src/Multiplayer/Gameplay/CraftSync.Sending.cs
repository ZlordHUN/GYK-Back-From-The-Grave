using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private const float CraftSnapshotQueueRetrySeconds = 1f;
        private bool dispatchingCraftSnapshot;
        private CapturedCraftSnapshot pendingCraftSnapshot;
        private float nextCraftSnapshotQueueRetryAt;
        private CraftSnapshotContext craftRetryContext;
        private ActorOperationSessionBinding craftRetrySession;

        private sealed class CapturedCraftSnapshot
        {
            internal readonly CraftCaptureProof Proof;
            internal readonly byte[] Payload;
            internal readonly string Fingerprint;
            internal readonly long[] DirtyIds;
            internal readonly object CommittedDirtyToken = new object();
            internal readonly CraftRefreshState Refresh;
            internal readonly PendingCraftWorkRelease[] Releases;

            internal CapturedCraftSnapshot(CraftCaptureProof proof, byte[] payload, string fingerprint, long[] dirtyIds,
                CraftRefreshState refresh, PendingCraftWorkRelease[] releases)
            {
                Proof = proof;
                Payload = (byte[])payload.Clone();
                Fingerprint = fingerprint;
                DirtyIds = dirtyIds;
                Refresh = refresh;
                Releases = releases;
            }
        }

        private void ResetCraftSnapshotSending()
        {
            ResetCraftRecovery();
            pendingCraftSnapshot = null;
            craftCaptureWasEmpty = false;
            craftRetryContext = null;
            craftRetrySession = null;
            nextCraftSnapshotQueueRetryAt = 0f;
            // Do not clear an active dispatch gate during a reentrant lifecycle
            // reset. Its original stack owns the gate until its finally runs.
        }

        public override void SendLocalSnapshot(bool force)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return;
            if (flushingCraftWorkReleases || handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot || dispatchingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive ||
                !IsStateReceiverReady || !IsOnline || !ShouldSend() ||
                !TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false)) return;
            FlushPendingCraftWorkReleases();
            if (!context.IsCurrent()) return;
            SendNormalCraftSnapshot(force);
            if (context.IsCurrent()) FlushPendingCraftWorkReleases();
            if (context.IsCurrent()) SendCraftRecoveryPage();
        }

        private void SendNormalCraftSnapshot(bool force)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return;
            if (handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot || dispatchingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                !IsStateReceiverReady || !ShouldSend() || GlobalRemoteApplyActive) return;
            if (craftRetryContext != null && craftRetryContext.IsCurrent() &&
                craftRetrySession != null && craftRetryContext.Transport.IsStateReceiverSessionBound(craftRetrySession) &&
                Time.realtimeSinceStartup < nextCraftSnapshotQueueRetryAt) return;

            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false)) return;
            var attemptSession = context.Session;
            // Explicit runtime maintenance stays outside passive native capture.
            maintainingCraftSnapshot = true;
            try
            {
                WGORegistry.Instance?.SnapshotAll();
                if (!context.IsCurrent() || !context.Transport.IsStateReceiverSessionBound(attemptSession)) return;
                if (context.Host) ExpireRemoteLeases(Time.realtimeSinceStartup,
                    () => context.IsCurrent() && context.Transport.IsStateReceiverSessionBound(attemptSession));
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot("Craft maintenance deferred: " + ex.Message);
                ScheduleCraftSnapshotRetry(context, attemptSession, CraftSnapshotQueueRetrySeconds);
                return;
            }
            finally { maintainingCraftSnapshot = false; }
            if (!context.IsCurrent() || !context.Transport.IsStateReceiverSessionBound(attemptSession)) return;
            craftCaptureWasEmpty = false;
            byte[] payload = CaptureSnapshot(out _);
            if (payload == null)
            {
                if (craftCaptureWasEmpty && context.IsCurrent() && context.Transport.IsStateReceiverSessionBound(attemptSession))
                {
                    // No backpressure occurred. Keep ordinary cadence without
                    // delaying newly started/dirty work's forced send.
                    craftRetryContext = null;
                    craftRetrySession = null;
                    nextCraftSnapshotQueueRetryAt = 0f;
                    ForceNextSend = false;
                    RecordPeriodicSnapshotAttempt();
                }
                else ScheduleCraftSnapshotRetry(context, attemptSession, SyncIntervalSeconds);
                return;
            }
            // An admitted packet is not an applied receipt. Re-send unchanged
            // sparse state at the normal interval too, so a paused station/new
            // recipient cannot be starved by a previous fingerprint. The force
            // flag still controls the inherited scheduler, not queue backoff.
            DispatchCapturedCraftSnapshot(payload);
        }

        private bool DispatchCapturedCraftSnapshot(byte[] payload)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;
            if (handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot || dispatchingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion) return false;
            var captured = pendingCraftSnapshot;
            // Detach before any callback-capable authorization/preparation. A
            // rejected, tampered or already used offer requires fresh capture.
            pendingCraftSnapshot = null;
            if (captured == null) return false;
            var proof = captured.Proof;
            bool accepted = false;
            dispatchingCraftSnapshot = true;
            try
            {
                if (!SameCraftSnapshotPayload(payload, captured.Payload) || GlobalRemoteApplyActive ||
                    proof.Session == null || !proof.IsCurrent()) return false;
                Func<bool> finalProof = () => !GlobalRemoteApplyActive && proof.IsCurrent();
                accepted = proof.Context.Host
                    ? proof.Context.Transport.TryBroadcastCraftSnapshot(captured.Payload, finalProof)
                    : proof.Context.Transport.TrySendCraftSnapshotToHost(captured.Payload, finalProof);
                if (!accepted)
                {
                    NoteCraftLane("Craft state not sent: the transport did not take it");
                    return false;
                }

                // Guarded transport owns all recipient copies now. Its return
                // path after the final proof has no callbacks. Commit without
                // further queries, allocation or native effects. An intervening
                // legacy event would have changed NextSequence and rejected the
                // final proof, rather than sharing this accepted sequence.
                proof.Context.Sequences.TryAdvance(proof.Sequence);
                NextSequence = proof.Context.Sequences.NextSequence;
                if (proof.Context.Host)
                {
                    if (craftRefreshState.Targets.Length == 0)
                        nextCraftRecoveryAt = Time.realtimeSinceStartup + SyncIntervalSeconds;
                    craftRefreshState = captured.Refresh;
                }
                foreach (long id in captured.DirtyIds)
                {
                    dirtyWgoUniqueIds.Remove(id);
                    unsentHostChanges.Remove(id);
                }
                craftDirtyToken = captured.CommittedDirtyToken;
                LastSentFingerprint = captured.Fingerprint;
                ForceNextSend = false;
                craftRetryContext = null;
                craftRetrySession = null;
                nextCraftSnapshotQueueRetryAt = 0f;
                RecordPeriodicSnapshotAttempt();
                foreach (var release in captured.Releases) release.SnapshotQueued = true;
                // Diagnostics only, after the commit above.
                NoteCraftLane("Sent craft state (" + proof.Facts.Count + " station(s) checked)");
                return true;
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot("Craft snapshot queue admission deferred: " + ex.Message);
                return false;
            }
            finally
            {
                dispatchingCraftSnapshot = false;
                if (!accepted) ScheduleCraftSnapshotRetry(proof.Context, proof.Session, CraftSnapshotQueueRetrySeconds);
            }
        }

        private void ScheduleCraftSnapshotRetry(CraftSnapshotContext context, ActorOperationSessionBinding session, float delay)
        {
            // An old callback must not overwrite the new receiver's scheduling
            // or fingerprint. Subscription-only and native/session replacement
            // also invalidate the deadline when the next attempt checks it.
            if (!context.IsCurrent() || session == null || !context.Transport.IsStateReceiverSessionBound(session)) return;
            craftRetryContext = context;
            craftRetrySession = session;
            nextCraftSnapshotQueueRetryAt = Time.realtimeSinceStartup + delay;
            ForceNextSend = true;
            RecordPeriodicSnapshotAttempt();
        }

        private static bool SameCraftSnapshotPayload(byte[] supplied, byte[] captured)
        {
            if (supplied == null || captured == null || supplied.Length != captured.Length) return false;
            for (int i = 0; i < supplied.Length; i++) if (supplied[i] != captured[i]) return false;
            return true;
        }
    }
}
