using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private const int MaxCraftRecoveryPageEntries = 64;
        private CraftRefreshState craftRefreshState = new CraftRefreshState(new CraftEventTarget[0], 0);
        private float nextCraftRecoveryAt;

        // Retain eligibility, never old station bytes. Receiver/subscription and
        // native identity belong to each target's exact capture context. Reset
        // clears this journal because legacy runtime leases also reset there.
        private sealed class CraftRefreshState
        {
            internal readonly CraftEventTarget[] Targets;
            internal readonly int Cursor;
            internal CraftRefreshState(CraftEventTarget[] targets, int cursor)
            { Targets = targets; Cursor = cursor; }
        }

        private void ResetCraftRecovery()
        {
            craftRefreshState = new CraftRefreshState(new CraftEventTarget[0], 0);
            nextCraftRecoveryAt = 0f;
        }

        private void ForgetCraftRefreshTarget(WorldGameObject wgo)
        {
            var old = craftRefreshState;
            var retained = new List<CraftEventTarget>(old.Targets.Length);
            foreach (var target in old.Targets)
                if (!ReferenceEquals(target.Wgo, wgo)) retained.Add(target);
            // Also revoke pending publication when the target was not enrolled:
            // a grant may occur during its first outgoing queue admission.
            var targets = retained.ToArray();
            craftRefreshState = new CraftRefreshState(targets, GetCraftRefreshCursor(old, targets));
        }

        private static int GetCraftRefreshCursor(CraftRefreshState old, IList<CraftEventTarget> targets)
        {
            if (targets.Count == 0 || old.Targets.Length == 0) return 0;
            var slots = new Dictionary<WorldGameObject, int>();
            for (int i = 0; i < targets.Count; i++) slots.Add(targets[i].Wgo, i);
            // If the current anchor was removed, keep its first surviving
            // successor. Unrelated grants must not restart every page at zero.
            for (int offset = 0; offset < old.Targets.Length; offset++)
                if (slots.TryGetValue(old.Targets[(old.Cursor + offset) % old.Targets.Length].Wgo, out int slot)) return slot;
            return 0;
        }

        private bool TryPrepareCraftRefreshEnrollment(CraftCaptureProof proof, out CraftRefreshState next)
        {
            next = proof.RefreshState;
            if (!proof.Context.Host) return true;
            var old = proof.RefreshState;
            var targets = new List<CraftEventTarget>();
            var slots = new Dictionary<WorldGameObject, int>();
            foreach (var target in old.Targets)
            {
                if (!target.IsCurrent() || !ReferenceEquals(proof.Targets.GetCapturedCraft(target.Wgo), target.Craft) ||
                    remoteCraftAuthority.ContainsKey(target.UniqueId)) continue;
                slots.Add(target.Wgo, targets.Count); targets.Add(target);
            }
            foreach (var fact in proof.Facts)
            {
                if (fact.Native == null) continue;
                if (!CraftEventTarget.TryCapture(proof.Context, fact.Target, fact.Craft, out var target)) return false;
                if (slots.TryGetValue(fact.Target, out int index)) targets[index] = target;
                else
                {
                    if (targets.Count >= CraftSnapshotTargets.MaxSourceObjects) return false;
                    slots.Add(fact.Target, targets.Count); targets.Add(target);
                }
            }
            int cursor = GetCraftRefreshCursor(old, targets);
            next = new CraftRefreshState(targets.ToArray(), cursor);
            return proof.IsCurrentAfterPassiveStep();
        }

        // Ordinary active/dirty traffic keeps priority and its complete-batch
        // semantics. Recovery uses a separate bounded, rotating idle-only page
        // and never retires dirty intent or commits the normal fingerprint.
        private void SendCraftRecoveryPage()
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return;
            if (handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot || dispatchingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive ||
                !IsStateReceiverReady || !IsOnline || !IsHost || !ShouldSend() || Time.realtimeSinceStartup < nextCraftRecoveryAt) return;
            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) ||
                !context.Host || NextSequence == uint.MaxValue || craftRefreshState.Targets.Length == 0) return;
            var original = craftRefreshState;
            capturingCraftSnapshot = true;
            try
            {
                if (!CraftSnapshotTargets.TryCaptureCached(out var targets)) return;
                var proof = new CraftCaptureProof
                {
                    Context = context, Targets = targets, Session = context.Session,
                    DirtyToken = craftDirtyToken, Dirty = new HashSet<long>(dirtyWgoUniqueIds),
                    Sequence = NextSequence, RefreshState = original, WorkReleaseToken = craftWorkReleaseToken
                };
                if (!proof.IsCurrent()) return;
                // Prune obsolete identities without redirecting to same-UID or
                // nearest replacements. This is selection maintenance, not an ACK.
                var retained = new List<CraftEventTarget>();
                foreach (var target in original.Targets)
                {
                    if (!target.IsCurrent() || !ReferenceEquals(targets.GetCapturedCraft(target.Wgo), target.Craft) ||
                        remoteCraftAuthority.ContainsKey(target.UniqueId)) continue;
                    retained.Add(target);
                }
                var records = retained.ToArray();
                int start = GetCraftRefreshCursor(original, records);
                var entries = new List<CraftStateEntry>();
                var ids = new HashSet<long>();
                CraftSnapshot snapshot = null;
                int cursor = start;
                for (int scanned = 0; scanned < records.Length; scanned++)
                {
                    int index = (start + scanned) % records.Length;
                    var target = records[index];
                    var wgo = target.Wgo;
                    var craft = target.Craft;
                    var fact = new CraftSelectionFact { Target = wgo, Craft = craft, Policy = CaptureCraftPolicy(target.UniqueId) };
                    fact.HasProgress = CraftNativeCapture.TryReadProgress(wgo, out fact.Progress, out fact.ProgressData, out fact.ProgressParameters);
                    fact.RawCrafting = craft.is_crafting;
                    fact.Queue = craft.craft_queue;
                    fact.QueueCount = fact.Queue == null ? 0 : fact.Queue.Count;
                    proof.Facts.Add(fact);
                    cursor = (index + 1) % records.Length;
                    if (fact.Policy.HasOwner || proof.Dirty.Contains(target.UniqueId) || fact.RawCrafting ||
                        (fact.HasProgress && fact.Progress > 0f) || fact.QueueCount != 0) continue;
                    if (!fact.HasProgress || !target.IsCurrent() || !targets.IsTargetCurrent(wgo) ||
                        !CraftNativeCapture.TryCapture(wgo, craft, out fact.Native)) return;
                    var entry = fact.Native.CopyEntry();
                    if (entry.UniqueId > 0 && !ids.Add(entry.UniqueId)) return;
                    entries.Add(entry);
                    if (!CraftSnapshotCodec.TryCreateLive(proof.Sequence, entries, out var candidate))
                    {
                        // Each captured record already passed the grammar. Only
                        // the page's byte budget may split this explicit window;
                        // the excluded whole row remains first for the next page.
                        entries.RemoveAt(entries.Count - 1);
                        cursor = index;
                        if (entries.Count == 0) return;
                        break;
                    }
                    snapshot = candidate;
                    if (entries.Count == MaxCraftRecoveryPageEntries) break;
                }
                var next = new CraftRefreshState(records, records.Length == 0 ? 0 : cursor);
                if (entries.Count == 0)
                {
                    if (proof.IsCurrent()) craftRefreshState = next;
                    return;
                }
                if (!CraftSnapshotCodec.TryEncode(snapshot, out var body) ||
                    !CraftMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId, context.Session.Epoch,
                        context.Session.LocalActorSteamId, body, out var payload) || !proof.IsCurrent()) return;
                // Capture is complete. Lease/completion events must remain live
                // during callback-capable admission, as for ordinary snapshots.
                // Such an event can revoke this page, not be silently dropped.
                capturingCraftSnapshot = false;
                dispatchingCraftSnapshot = true;
                if (!context.Authorize(() => proof.IsCurrent(), outgoing: true) || !proof.IsCurrent()) return;
                if (!context.Transport.TryBroadcastCraftSnapshot(payload, () => !GlobalRemoteApplyActive && proof.IsCurrent())) return;
                // Queue return is callback-free. Prospective journal/cursor were
                // allocated above; no state bytes, lookup or native write follows.
                context.Sequences.TryAdvance(proof.Sequence);
                NextSequence = context.Sequences.NextSequence;
                craftRefreshState = next;
            }
            catch (Exception ex) { WarnCraftSnapshot("Idle craft recovery deferred: " + ex.Message); }
            finally
            {
                capturingCraftSnapshot = false;
                dispatchingCraftSnapshot = false;
                // No ordinary dirty/fingerprint/retry state is consumed here.
                // Even repeated force calls cannot spin a failed recovery queue.
                if (CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) && context.IsCurrent())
                    nextCraftRecoveryAt = Time.realtimeSinceStartup + SyncIntervalSeconds;
            }
        }
    }
}
