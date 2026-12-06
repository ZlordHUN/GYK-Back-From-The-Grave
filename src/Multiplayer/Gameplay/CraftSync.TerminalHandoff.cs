using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        internal sealed class LocalCraftEnd
        {
            internal CraftSync Receiver;
            internal object Operation;
        }

        private sealed class CraftEndOperation
        {
            internal CraftEventTarget Target;
            internal CraftEndOperation Parent, Root;
            internal CraftPolicy Policy;
            internal ClientLease Lease;
            internal uint LeaseRevision;
            internal bool Eligible, Invalid, Consumed, CleanupSuppressed;
            // The recipe whose item this End finishes, read before End runs.
            internal string EndedRecipeId;
        }

        private readonly Dictionary<CraftComponent, CraftEndOperation> localCraftEnds =
            new Dictionary<CraftComponent, CraftEndOperation>();

        private void ResetLocalCraftEnds()
        {
            foreach (var operation in localCraftEnds.Values) operation.Root.Invalid = true;
            localCraftEnds.Clear();
        }

        private void InvalidateLocalCraftEnd(CraftComponent craft)
        {
            if (isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive || craft == null) return;
            if (localCraftEnds.TryGetValue(craft, out var operation) &&
                operation.Root.Eligible && ReferenceEquals(operation.Target.Wgo, craft.wgo))
                operation.Root.Invalid = true;
        }

        private void InvalidateLocalCraftEnd(long id)
        {
            foreach (var operation in localCraftEnds.Values)
                if (operation.Target.UniqueId == id) operation.Root.Invalid = true;
        }

        private bool IsCraftEndOwnerCurrent(CraftEndOperation operation)
        {
            if (operation == null || operation.Root.Invalid || !operation.Target.IsCurrent() ||
                !ReferenceEquals(operation.Target.Context.Receiver, this)) return false;
            var root = operation.Root;
            // Legacy End may start its next queued operation or perform the old
            // nested idle cleanup. Preserve that existing behavior; only the
            // eligible one-off scope retains the original lease through End.
            if (!root.Eligible) return root.Target.IsCurrent();
            long id = root.Target.UniqueId;
            clientStationLeases.TryGetValue(id, out var lease);
            return root.Target.IsCurrent() && root.Policy.EqualsPolicy(CaptureCraftPolicy(id)) &&
                ReferenceEquals(lease, root.Lease) && (lease == null || lease.Revision == root.LeaseRevision);
        }

        private bool SuppressCleanupDuringLocalCraftEnd(CraftComponent craft)
        {
            if (craft == null || !localCraftEnds.TryGetValue(craft, out var operation) ||
                !operation.Root.Eligible || !IsCraftEndOwnerCurrent(operation)) return false;
            operation.Root.CleanupSuppressed = true;
            return true;
        }

        internal LocalCraftEnd CaptureLocalCraftEnd(CraftComponent craft)
        {
            if (!IsSyncEnabled || !IsOnline || isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive ||
                craft == null || !TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) ||
                !CraftEventTarget.TryCapture(context, craft.wgo, craft, out var target)) return null;
            localCraftEnds.TryGetValue(craft, out var parent);
            if (parent != null && !IsCraftEndOwnerCurrent(parent))
            {
                // A new operation may synchronously finish before an invalid
                // ancestor unwinds. It needs its own scope; the old finally
                // cannot pop this replacement dictionary entry.
                parent.Root.Invalid = true;
                parent = null;
            }
            clientStationLeases.TryGetValue(target.UniqueId, out var lease);
            var operation = new CraftEndOperation
            {
                Target = target, Parent = parent, Policy = CaptureCraftPolicy(target.UniqueId),
                Lease = lease, LeaseRevision = lease?.Revision ?? 0,
                EndedRecipeId = craft.current_craft?.id
            };
            operation.Root = parent?.Root ?? operation;
            // This slice deliberately excludes repetitions, pending queues and
            // native replacement. Their operation/custody order is separate.
            operation.Eligible = parent != null ? parent.Root.Eligible :
                operation.Policy.Local && !operation.Policy.HasOwner &&
                craft.is_crafting && craft.current_craft != null && craft.craft_amount <= 1 &&
                string.IsNullOrEmpty(craft.current_craft.change_wgo) &&
                craft.craft_queue != null && craft.craft_queue.Count == 0 &&
                !IsDynamicMobCraft(craft) && CraftNativeCapture.TryCapture(target.Wgo, craft, out _);
            if (parent == null && !operation.Eligible &&
                pendingCraftWorkReleases.TryGetValue(target.UniqueId, out var pending) &&
                pending.Terminal && ReferenceEquals(pending.Target.Craft, craft) &&
                ReferenceEquals(pending.Target.Wgo, target.Wgo) && IsCraftWorkReleaseOwnerCurrent(pending) &&
                IsIdleCraftEnd(operation)) operation.Eligible = true;
            if (!IsCraftEndOwnerCurrent(operation)) return null;
            localCraftEnds[craft] = operation;
            return new LocalCraftEnd { Receiver = this, Operation = operation };
        }

        private static bool IsIdleCraftEnd(CraftEndOperation operation)
        {
            var craft = operation.Target.Craft;
            return !craft.is_crafting && craft.current_craft == null &&
                craft.craft_queue != null && craft.craft_queue.Count == 0 &&
                CraftNativeCapture.TryCapture(operation.Target.Wgo, craft, out var native) &&
                native.CopyEntry().Progress == 0f && native.IsCurrent();
        }

        private void LeaveLocalCraftEnd(CraftEndOperation operation)
        {
            var craft = operation.Target.Craft;
            if (!localCraftEnds.TryGetValue(craft, out var current) || !ReferenceEquals(current, operation)) return;
            if (operation.Parent == null) localCraftEnds.Remove(craft);
            else localCraftEnds[craft] = operation.Parent;
        }

        internal void NotifyLocalCraftEnd(CraftComponent craft, LocalCraftEnd token)
        {
            var operation = token?.Operation as CraftEndOperation;
            if (operation == null || !ReferenceEquals(token.Receiver, this) || operation.Consumed) return;
            operation.Consumed = true;
            try
            {
                if (!ReferenceEquals(operation.Target.Craft, craft) || !IsCraftEndOwnerCurrent(operation)) return;
                // Only the outer native End owns publication. Nested queue callbacks
                // cannot prematurely retire its lease or publish an intermediate row.
                if (operation.Parent != null) return;
                if (operation.Eligible)
                {
                    if (!IsIdleCraftEnd(operation) || !IsCraftEndOwnerCurrent(operation)) return;
                    BeginPausedCraftWorkRelease(craft, operation.Target, terminal: true);
                }
                else
                {
                    // Preserve the existing queued/amount/replacement behavior;
                    // this is not a claim of seamless continuous lease ownership.
                    NotifyLocalCraftEnded(craft, operation.EndedRecipeId);
                }
                if (operation.Root.Invalid || !operation.Target.IsCurrent()) return;
                if (!operation.Target.Context.Host)
                {
                    // Keep the pre-existing nested table/corpse publication, but
                    // never redirect an obsolete End postfix into a new session.
                    if (!operation.Target.Context.Authorize(() => !operation.Root.Invalid &&
                            operation.Target.IsCurrent(), outgoing: true)) return;
                    InventorySync.Instance?.NotifyInventoryMutated(operation.Target.Wgo, force: true);
                    if (operation.Root.Invalid || !operation.Target.IsCurrent()) return;
                }
                if (!IsDynamicMobCraft(craft))
                {
                    MarkCraftDirtyId(operation.Target.UniqueId);
                    ForceNextSend = true;
                }
            }
            finally { LeaveLocalCraftEnd(operation); }
        }

        internal void AbortLocalCraftEnd(LocalCraftEnd token)
        {
            var operation = token?.Operation as CraftEndOperation;
            if (operation == null || !ReferenceEquals(token.Receiver, this) || operation.Consumed) return;
            operation.Consumed = true;
            try
            {
                var root = operation.Root;
                bool abandon = root.Eligible && root.CleanupSuppressed &&
                    IsCraftEndOwnerCurrent(operation) && IsIdleCraftEnd(root);
                root.Invalid = true;
                if (!abandon) return;
                // Restore bounded failure behavior after suppressing the nested
                // idle cleanup. No snapshot/release is claimed to have succeeded;
                // the remote lease is left to its own expiry/recovery rules.
                long id = root.Target.UniqueId;
                locallyOwnedCrafts.Remove(id);
                if (root.Lease != null) clientStationLeases.Remove(id);
                localAuthorityReleaseAt.Remove(id);
                CancelPendingCraftWorkRelease(id);
                if (root.Target.Context.Host) IncrementLeaseRevision(id);
                WarnCraftSnapshot($"Native craft End failed after deferred cleanup (uid={id}); original local ownership abandoned without final-state propagation.");
            }
            finally { LeaveLocalCraftEnd(operation); }
        }

        private bool HasPendingTerminalCraftHandoff(long id) =>
            pendingCraftWorkReleases.TryGetValue(id, out var pending) && pending.Terminal &&
            locallyOwnedCrafts.Contains(id);
    }
}
