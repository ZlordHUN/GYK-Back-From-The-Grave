using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private const int MaxRememberedCraftPresentations = 512;
        private const float CraftPresentationRecoverySeconds = 15f;
        private readonly Dictionary<long, PresentedCraftState> presentedCraftStates =
            new Dictionary<long, PresentedCraftState>();

        private sealed class PresentedCraftState
        {
            internal CraftSnapshotContext Scope;
            internal WorldGameObject Target;
            internal CraftComponent Craft;
            internal CraftNativeCapture Native;
            internal CraftNativePreservation Preservation;
            internal CraftPolicy Policy;
            internal float PresentedAt;
        }

        // This is only a last-successful presentation receipt, never cached
        // authority or a replacement for this packet's complete native preflight.
        // Even identical state gets a bounded presentation repair heartbeat.
        private bool TryReuseCraftPresentation(CraftSnapshotContext context,
            PreparedCraftEntry prepared, out PresentedCraftState presented)
        {
            presented = null;
            if (!presentedCraftStates.TryGetValue(prepared.Target.unique_id, out var previous)) return false;
            float now = Time.realtimeSinceStartup;
            if (prepared.Policy.HasCompletion || prepared.Preservation == null ||
                prepared.Preservation.HasDurabilityChanges || prepared.Before == null ||
                !ReferenceEquals(previous.Target, prepared.Target) || !ReferenceEquals(previous.Craft, prepared.Craft) ||
                previous.Scope.Sender != context.Sender ||
                !ReferenceEquals(previous.Scope.Session, context.Session) || !previous.Scope.IsCurrent() ||
                !previous.Policy.EqualsPolicy(prepared.Policy) || !previous.Native.IsCurrent() ||
                (previous.Preservation != null && !previous.Preservation.IsCurrent()) ||
                now < previous.PresentedAt || now - previous.PresentedAt >= CraftPresentationRecoverySeconds)
            {
                presentedCraftStates.Remove(prepared.Target.unique_id);
                return false;
            }

            var before = prepared.Before.CopyEntry();
            var incoming = prepared.Entry;
            // The progress ApplyEntry would write: the incoming value, except
            // at shared work and over this client's own work on the item it
            // went on with, where the larger value stays.
            float progress = before.IsCrafting && incoming.IsCrafting &&
                before.CurrentCraftId == incoming.CurrentCraftId &&
                KeepsLargerProgress(prepared.Craft, prepared.Target.unique_id, prepared.Target)
                ? Mathf.Max(before.Progress, incoming.Progress) : incoming.Progress;
            // The raw predicate also protects hidden/normalized native fields;
            // equality of Expected alone cannot certify an unchanged request.
            if (!CraftNativeProjection.CanPreserveSerializedState(before, incoming) ||
                !CraftNativeProjection.Matches(before, CraftNativeProjection.Expected(before, incoming, progress)))
            {
                presentedCraftStates.Remove(prepared.Target.unique_id);
                return false;
            }
            presented = previous;
            return true;
        }

        private void RememberCraftPresentation(CraftSnapshotContext context,
            PreparedCraftEntry prepared, PresentedCraftState reused)
        {
            if (prepared.Applied == null) return;
            if (reused != null)
            {
                // Lease renewal/release is still performed for every accepted
                // host row, but must not slide the native repair heartbeat.
                reused.Policy = prepared.Policy;
                return;
            }
            // A deserializing apply has no pre-write preservation proof. Pin its
            // resulting consumed/queue/item identities now too; otherwise a
            // later hidden custody-list replacement could look unchanged.
            var preservation = prepared.Preservation;
            if (preservation == null &&
                !CraftNativePreservation.TryCapture(prepared.Target, prepared.Craft, out preservation)) return;
            if (!preservation.MatchesTarget(prepared.Target, prepared.Craft)) return;
            if (!presentedCraftStates.ContainsKey(prepared.Target.unique_id) &&
                presentedCraftStates.Count >= MaxRememberedCraftPresentations)
                presentedCraftStates.Clear();
            presentedCraftStates[prepared.Target.unique_id] = new PresentedCraftState
            {
                // Do not retain old packet bodies in this bounded presentation
                // cache. Only passive lifetime facts are carried across packets.
                Scope = context.CopyPresentationScope(), Target = prepared.Target, Craft = prepared.Craft,
                Native = prepared.Applied, Preservation = preservation,
                Policy = prepared.Policy, PresentedAt = Time.realtimeSinceStartup
            };
        }
    }
}
