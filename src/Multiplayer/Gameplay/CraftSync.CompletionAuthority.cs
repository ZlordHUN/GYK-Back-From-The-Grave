using System;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private void RevokeReleasedCraftCompletionForLocalStart(CraftComponent craft)
        {
            if (!IsSyncEnabled || !IsOnline || !IsHost || isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive || craft?.wgo == null) return;
            // A real native start invalidates the old compatibility allowance
            // even if later live authorization fails. This grants no authority
            // and does not clear anyone's current lease. A reused ID must not
            // inherit the old station's released-completion allowance either.
            recentlyReleasedRemoteLeases.Remove(craft.wgo.unique_id);
        }

        // A released lease is a short-lived compatibility allowance, not a
        // per-operation receipt. Never let it authorize writes after a takeover.
        private sealed class CraftCompletionAuthority
        {
            internal CraftSnapshotContext Context;
            internal CraftEventTarget Target;
            internal long UniqueId;
            internal CraftNativeCapture Before, Applied;
            private CraftPolicy policy;
            private ReleasedRemoteLease released;
            private ulong releasedOwner;
            private uint releasedRevision;
            private float releasedExpiry;
            private bool usesReleased, releasedUnversioned, releasedHold, invalid;
            // Admitted under its sender's live item-boundary hold. Retire leaves
            // that hold in place: it ends at its own time or at the holder's
            // grant, release or departure, and is never renewed.
            private bool admittedByHold;

            internal static bool TryCapture(CraftSnapshotContext context, CraftEventTarget target,
                long id, ulong sender, uint revision, string craftId, out CraftCompletionAuthority proof)
            {
                proof = null;
                if (id <= 0 || revision == uint.MaxValue || !EventIsCurrent(context, target)) return false;
                if (target != null && target.Craft == null) return false;
                var receiver = context.Receiver;
                var captured = new CraftCompletionAuthority
                {
                    Context = context, Target = target, UniqueId = id,
                    policy = receiver.CaptureCraftPolicy(id)
                };
                receiver.recentlyReleasedRemoteLeases.TryGetValue(id, out captured.released);
                if (captured.released != null)
                {
                    captured.releasedOwner = captured.released.OwnerSteamId;
                    captured.releasedRevision = captured.released.Revision;
                    captured.releasedExpiry = captured.released.ExpiresAt;
                    captured.releasedUnversioned = captured.released.Unversioned;
                    captured.releasedHold = captured.released.AfterCompletion;
                }
                var state = captured.policy;
                float now = Time.realtimeSinceStartup;
                if (state.Preserve || (state.HasExpiry && (!FiniteDeadline(state.Expiry) || now >= state.Expiry)))
                    return false;
                bool current = revision != 0U && !state.Unversioned && state.HasOwner && state.HasExpiry && state.Owner == sender &&
                    state.HasRevision && state.Revision == revision;
                // An item-boundary hold follows an item already booked. It keeps
                // the station for the holder's next request and admits no
                // versioned completion (its own rule is below).
                bool recentlyReleased = captured.released != null && captured.releasedOwner == sender &&
                    !captured.releasedHold && FiniteDeadline(captured.releasedExpiry) &&
                    now <= captured.releasedExpiry && !state.HasOwner && !state.HasExpiry &&
                    state.HasRevision && captured.releasedRevision != uint.MaxValue &&
                    state.Revision == captured.releasedRevision + 1 &&
                    ((revision == 0U && (captured.releasedUnversioned || captured.releasedRevision == 0U)) ||
                     (revision != 0U && !captured.releasedUnversioned && captured.releasedRevision == revision));
                var component = target?.Craft;
                // Non-arbitrated grave/removal work can legitimately use zero
                // even after this station has held a nonzero lease revision. At
                // a station that takes the lease, a live item-boundary hold
                // (TryGetItemBoundaryHold: unexpired, on this station, which still
                // crafts its recipe) admits a revision-0 completion from its
                // holder only, whose next item can end before its next grant. A
                // station nobody owns or holds still admits one from any member:
                // an honest completion can carry revision 0 after its player
                // handed the station back (a survey completes when its player
                // confirms the dialog), and the host cannot tell them apart.
                ReleasedRemoteLease hold = null;
                bool held = revision == 0U && !state.HasOwner && component != null &&
                    IsExclusiveStationWork(component, component.current_craft) &&
                    receiver.TryGetItemBoundaryHold(target, now, out hold, retireStale: false);
                bool legacy = revision == 0 &&
                    (state.HasOwner ? state.Owner == sender : !held || hold.OwnerSteamId == sender) &&
                    (component == null || (component.is_crafting && component.current_craft?.id == craftId));
                if (!current && !recentlyReleased && !legacy) return false;
                captured.usesReleased = !current && recentlyReleased;
                // A live hold is never a current lease or a release record, and
                // it let only its holder through above.
                captured.admittedByHold = held;
                if (component != null &&
                    !CraftNativeCapture.TryCapture(target.Wgo, component, out captured.Before)) return false;
                if (!captured.IsCurrent()) return false;
                proof = captured;
                return true;
            }

            internal bool IsCurrent()
            {
                if (invalid) return false;
                var receiver = Context.Receiver;
                bool current = EventIsCurrent(Context, Target) &&
                    policy.EqualsPolicy(receiver.CaptureCraftPolicy(UniqueId));
                receiver.recentlyReleasedRemoteLeases.TryGetValue(UniqueId, out var currentReleased);
                current = current && ReferenceEquals(currentReleased, released) &&
                    (released == null || (released.OwnerSteamId == releasedOwner &&
                        released.Revision == releasedRevision && released.Unversioned == releasedUnversioned &&
                        released.ExpiresAt.Equals(releasedExpiry))) &&
                    (!policy.HasExpiry || Time.realtimeSinceStartup < policy.Expiry) &&
                    (!usesReleased || Time.realtimeSinceStartup <= releasedExpiry) &&
                    (Before == null || Before.IsCurrent()) && (Applied == null || Applied.IsCurrent());
                if (!current) invalid = true;
                return current;
            }

            // ApplyEntry intentionally mutates this one native projection. Its
            // own before/readback guards bridge that phase; authority stays pinned.
            internal CraftNativeCapture BeginApply()
            {
                if (!IsCurrent()) return null;
                var before = Before;
                Before = null;
                return before;
            }

            internal bool FinishApply()
            {
                // ApplyEntry may retire its local completion marker immediately
                // after its final guard. Accept only that known callback-free
                // deletion, never a replacement marker or any authority change.
                var next = Context.Receiver.CaptureCraftPolicy(UniqueId);
                if (policy.HasCompletion && !next.HasCompletion)
                {
                    policy.HasCompletion = false;
                    policy.Completion = null;
                }
                return IsCurrent() && Applied != null;
            }

            internal void Retire()
            {
                // Caller performs the final proof immediately before entering
                // this callback-free commit. Never remove a foreign/new owner.
                var receiver = Context.Receiver;
                if (policy.HasOwner)
                {
                    receiver.remoteCraftAuthority.Remove(UniqueId);
                    receiver.remoteUnversionedCraftAuthority.Remove(UniqueId);
                    receiver.remoteCraftAuthorityExpiresAt.Remove(UniqueId);
                    receiver.IncrementLeaseRevision(UniqueId);
                }
                // Remove only the release record this completion was admitted
                // under. The handler may just have replaced it with an
                // item-boundary hold for the same holder, which stays.
                // A completion admitted under a live hold leaves that hold while
                // the station goes on crafting its recipe; the last item ends it.
                bool keepHold = admittedByHold && released != null && Target != null &&
                    IsCraftingRecipe(Target.Craft, released.CraftId);
                if (released != null && !keepHold)
                {
                    if (receiver.recentlyReleasedRemoteLeases.TryGetValue(
                            UniqueId, out ReleasedRemoteLease currentReleased) &&
                        ReferenceEquals(currentReleased, released))
                    {
                        receiver.recentlyReleasedRemoteLeases.Remove(UniqueId);
                    }
                }
            }

            private static bool FiniteDeadline(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private void PublishPerformedCraftCompletion(CraftSnapshotContext context, CraftEventTarget target)
        {
            // A callback may invalidate station authority after native campaign
            // bookkeeping ran. Publish that work without granting station writes.
            if (!EventLifetimeIsCurrent(context, target)) return;
            TechSync.Instance?.MarkDirty();
            if (EventLifetimeIsCurrent(context, target)) QuestSync.Instance?.MarkDirty();
        }
    }
}
