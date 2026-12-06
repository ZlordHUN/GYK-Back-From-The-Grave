using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private const float CraftWorkReleaseTimeoutSeconds = 5f;
        private const float CraftWorkReleaseRetrySeconds = 1f;
        private readonly Dictionary<long, PendingCraftWorkRelease> pendingCraftWorkReleases =
            new Dictionary<long, PendingCraftWorkRelease>();
        private object craftWorkReleaseToken = new object();
        private bool flushingCraftWorkReleases;

        // This ticket retains the stopped native state, not network bytes or a
        // host-applied receipt. A new work action/grant cancels its dictionary
        // identity even when that action resumes the same recipe and progress.
        private sealed class PendingCraftWorkRelease
        {
            internal CraftEventTarget Target;
            internal CraftNativeCapture Native;
            internal ClientLease Lease;
            internal uint LeaseRevision;
            internal bool SnapshotQueued, Terminal;
            internal float Deadline, NextReleaseAttemptAt;
        }

        private void ResetPendingCraftWorkReleases()
        {
            pendingCraftWorkReleases.Clear();
            craftWorkReleaseToken = new object();
            // An active flush owns its stack guard across reentrant resets.
        }

        private void CancelPendingCraftWorkRelease(long uniqueId)
        {
            if (pendingCraftWorkReleases.Remove(uniqueId)) craftWorkReleaseToken = new object();
        }

        private void CancelPendingCraftWorkReleaseForNative(CraftComponent craft)
        {
            // Start/work-start notifications follow the actual native action.
            // Retire its old stop token before any fallible live authorization,
            // including a same-value restart. Never redirect through a reused ID.
            var wgo = craft?.wgo;
            if (wgo != null && pendingCraftWorkReleases.TryGetValue(wgo.unique_id, out var pending) &&
                ReferenceEquals(pending.Target.Craft, craft) && ReferenceEquals(pending.Target.Wgo, wgo))
                CancelPendingCraftWorkRelease(wgo.unique_id);
        }

        private void RemovePendingCraftWorkRelease(PendingCraftWorkRelease pending)
        {
            if (pending != null && pending.Target != null &&
                pendingCraftWorkReleases.TryGetValue(pending.Target.UniqueId, out var current) &&
                ReferenceEquals(current, pending)) CancelPendingCraftWorkRelease(pending.Target.UniqueId);
        }

        private bool IsCraftWorkReleaseOwnerCurrent(PendingCraftWorkRelease pending)
        {
            if (pending == null || pending.Target == null ||
                !ReferenceEquals(pending.Target.Context.Receiver, this) || !pending.Target.IsCurrent()) return false;
            long id = pending.Target.UniqueId;
            if (!pendingCraftWorkReleases.TryGetValue(id, out var current) || !ReferenceEquals(current, pending) ||
                !locallyOwnedCrafts.Contains(id)) return false;
            clientStationLeases.TryGetValue(id, out var lease);
            return ReferenceEquals(lease, pending.Lease) && (lease == null || lease.Revision == pending.LeaseRevision) &&
                (!pending.Target.Context.Host || !remoteCraftAuthority.ContainsKey(id));
        }

        private bool IsCraftWorkReleaseCurrent(PendingCraftWorkRelease pending) =>
            IsCraftWorkReleaseOwnerCurrent(pending) && pending.Native != null && pending.Native.IsCurrent() &&
            Time.realtimeSinceStartup < pending.Deadline;

        private void BeginPausedCraftWorkRelease(CraftComponent craft, CraftEventTarget target, bool terminal = false)
        {
            if (target == null || craft == null || !ReferenceEquals(target.Craft, craft) || !target.IsCurrent() ||
                !ReferenceEquals(target.Context.Receiver, this) || !locallyOwnedCrafts.Contains(target.UniqueId)) return;
            pendingCraftWorkReleases.TryGetValue(target.UniqueId, out var existing);
            if (!terminal && existing != null && existing.Terminal &&
                ReferenceEquals(existing.Target.Craft, craft) && ReferenceEquals(existing.Target.Wgo, target.Wgo) &&
                IsCraftWorkReleaseOwnerCurrent(existing))
            {
                // The ordinary work-stop callback can follow native End. It
                // cannot downgrade terminal protection or restart its deadline.
                // Genuine starts/grants explicitly revoke the old ticket.
                if (!flushingCraftWorkReleases) SendLocalSnapshot(force: true);
                return;
            }
            if (existing != null &&
                existing.Terminal == terminal &&
                IsCraftWorkReleaseOwnerCurrent(existing) && (existing.Native == null || existing.Native.IsCurrent()))
            {
                // Duplicate stop notifications do not prolong the deadline or
                // revoke a snapshot already owned by the reliable queue.
                if (!flushingCraftWorkReleases) SendLocalSnapshot(force: true);
                return;
            }

            clientStationLeases.TryGetValue(target.UniqueId, out var lease);
            uint revision = lease?.Revision ?? 0;
            bool captured = CraftNativeCapture.TryCapture(target.Wgo, craft, out var native);
            if (!target.IsCurrent() || !locallyOwnedCrafts.Contains(target.UniqueId)) return;
            clientStationLeases.TryGetValue(target.UniqueId, out var checkedLease);
            if (!ReferenceEquals(lease, checkedLease) || (lease != null && lease.Revision != revision)) return;
            // Repeated native End calls can refresh a terminal projection, but
            // cannot restart its original queue-handoff timeout indefinitely.
            float deadline = terminal && existing != null && existing.Terminal && IsCraftWorkReleaseOwnerCurrent(existing)
                ? existing.Deadline : Time.realtimeSinceStartup + CraftWorkReleaseTimeoutSeconds;
            var pending = new PendingCraftWorkRelease
            {
                Target = target, Native = captured ? native : null, Lease = lease, LeaseRevision = revision, Terminal = terminal,
                Deadline = deadline
            };
            pendingCraftWorkReleases[target.UniqueId] = pending;
            craftWorkReleaseToken = new object();
            MarkCraftDirtyId(target.UniqueId);
            ForceNextSend = true;
            if (!captured)
            {
                WarnCraftSnapshot("Paused craft state could not be captured; its local handoff remains bounded to five seconds.");
                if (!IsCraftWorkReleaseOwnerCurrent(pending)) return;
            }
            if (!flushingCraftWorkReleases) SendLocalSnapshot(force: true);
        }

        private bool TryPrepareCraftWorkReleases(CraftCaptureProof proof, out PendingCraftWorkRelease[] releases)
        {
            releases = null;
            if (proof == null || !proof.IsCurrentAfterPassiveStep()) return false;
            var selected = new List<PendingCraftWorkRelease>();
            foreach (var fact in proof.Facts)
            {
                if (fact.Native == null || !pendingCraftWorkReleases.TryGetValue(fact.Target.unique_id, out var pending) ||
                    pending.SnapshotQueued || !ReferenceEquals(pending.Target.Wgo, fact.Target) ||
                    !ReferenceEquals(pending.Target.Craft, fact.Craft) || !IsCraftWorkReleaseCurrent(pending)) continue;
                if (!fact.Native.IsCurrent()) return false;
                selected.Add(pending);
            }
            releases = selected.ToArray();
            return proof.IsCurrentAfterPassiveStep() && ArePreparedCraftWorkReleasesCurrent(releases);
        }

        private bool ArePreparedCraftWorkReleasesCurrent(PendingCraftWorkRelease[] releases)
        {
            if (releases == null) return true;
            foreach (var pending in releases)
                if (pending == null || pending.SnapshotQueued || !IsCraftWorkReleaseCurrent(pending)) return false;
            return true;
        }

        private void FlushPendingCraftWorkReleases()
        {
            if (flushingCraftWorkReleases || handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot ||
                maintainingCraftSnapshot || dispatchingCraftSnapshot || isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive || !IsStateReceiverReady || !IsOnline) return;
            flushingCraftWorkReleases = true;
            try
            {
                var snapshot = new List<PendingCraftWorkRelease>(pendingCraftWorkReleases.Values).ToArray();
                foreach (var pending in snapshot)
                {
                    if (!IsCraftWorkReleaseOwnerCurrent(pending) || (pending.Native != null && !pending.Native.IsCurrent()))
                    {
                        // An obsolete ticket cannot erase resumed/replaced work.
                        RemovePendingCraftWorkRelease(pending);
                        continue;
                    }
                    long id = pending.Target.UniqueId;
                    float now = Time.realtimeSinceStartup;
                    if (now >= pending.Deadline)
                    {
                        // Do not extend either peer's lease, or send a late
                        // unversioned release against a potentially new owner.
                        locallyOwnedCrafts.Remove(id);
                        if (pending.Lease != null) clientStationLeases.Remove(id);
                        localAuthorityReleaseAt.Remove(id);
                        RemovePendingCraftWorkRelease(pending);
                        WarnCraftSnapshot($"Paused craft handoff timed out (uid={id}); local ownership was retired without claiming host application.");
                        continue;
                    }
                    if (!pending.SnapshotQueued || pending.Native == null || now < pending.NextReleaseAttemptAt) continue;
                    pending.NextReleaseAttemptAt = now + CraftWorkReleaseRetrySeconds;
                    Func<bool> current = () => IsCraftWorkReleaseCurrent(pending);
                    var context = pending.Target.Context;
                    bool accepted = false;
                    try
                    {
                        if (!context.Authorize(current, outgoing: true) || !current()) continue;
                        accepted = context.Host || SendAuthorityRelease(pending.Target.Craft, pending.Target, current);
                    }
                    catch (Exception ex)
                    {
                        if (context.IsCurrent()) WarnCraftSnapshot("Paused craft release deferred: " + ex.Message);
                    }
                    if (!accepted || !current()) continue;

                    // Final ownership retirement follows snapshot admission and,
                    // for clients, release-event admission. This has no callbacks.
                    locallyOwnedCrafts.Remove(id);
                    if (pending.Lease != null) clientStationLeases.Remove(id);
                    localAuthorityReleaseAt[id] = Time.realtimeSinceStartup + LocalAuthorityReleaseSeconds;
                    if (context.Host)
                    {
                        // A stop's grace holds the station for nobody.
                        hostItemBoundaries.Remove(id);
                        remoteCraftAuthority.Remove(id);
                        remoteUnversionedCraftAuthority.Remove(id);
                        remoteCraftAuthorityExpiresAt.Remove(id);
                        IncrementLeaseRevision(id);
                        MarkCraftDirtyId(id);
                        ForceNextSend = true;
                    }
                    RemovePendingCraftWorkRelease(pending);
                    CoopMod.Logger.LogInfo($"{LogPrefix} Released paused craft work after queue admission (uid={id}).");
                }
            }
            finally { flushingCraftWorkReleases = false; }
        }
    }
}
