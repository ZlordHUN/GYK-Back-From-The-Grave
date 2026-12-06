using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync
    {
        private const int MaximumObservedTechUnlocks = 64;
        private const float ObservedTechUnlockLifetime = 60f;
        private const float ObservedTechUnlockPumpInterval = 0.25f;
        private readonly List<ObservedTechUnlock> observedTechUnlocks = new List<ObservedTechUnlock>();
        private object observedTechUnlockGeneration = new object();
        private float nextObservedTechUnlockPump;
        private bool pumpingObservedTechUnlocks;

        private sealed class ObservedTechUnlockScope
        {
            internal readonly TechSync Owner;
            internal readonly ReceiverBaselineTarget Target = new ReceiverBaselineTarget();
            internal readonly GameBalance Balance;
            private readonly object subscription, generation;
            internal ActorOperationSessionBinding Binding;
            internal GameSave Save => Target.Save;

            internal ObservedTechUnlockScope(TechSync owner)
            {
                Owner = owner;
                subscription = owner.StateReceiverSubscriptionCycle;
                generation = owner.observedTechUnlockGeneration;
                Balance = GameBalance.me;
            }

            internal bool IsStillBound() => IsPassivelyBound() &&
                ReferenceEquals(GameBalance.me, Balance) && IsPassivelyBound();

            internal bool IsPassivelyBound() => Binding != null && Target.IsStillBound(Owner) &&
                !Owner.IsHost && Balance != null &&
                subscription != null && ReferenceEquals(Owner.StateReceiverSubscriptionCycle, subscription) &&
                ReferenceEquals(Owner.observedTechUnlockGeneration, generation) &&
                ActorOperationSession.TryGetCurrent(Binding.LobbyId, Binding.LocalActorSteamId,
                    Binding.HostSteamId, out var current, out _) && SameSnapshotSession(current, Binding);

            internal bool IsCurrent() => Owner.TryGetSnapshotSender(new CSteamID(Binding.HostSteamId),
                out var current) && SameSnapshotSession(current, Binding) && IsStillBound();

            internal bool IsSameLifetime() =>
                ReferenceEquals(Owner.observedTechUnlockGeneration, generation);
        }

        private sealed class ObservedTechUnlock
        {
            internal ObservedTechUnlockScope Scope;
            internal string TechId;
            internal float ExpiresAt;
            internal ulong ConfirmedSequence;
        }

        private void ResetObservedTechUnlocks()
        {
            observedTechUnlockGeneration = new object();
            observedTechUnlocks.Clear();
            nextObservedTechUnlockPump = 0f;
        }

        private void QueueObservedTechUnlock(CSteamID sender, string techId)
        {
            if (IsHost || !IsStateReceiverReady || !IsOnline || !MainGame.game_started ||
                applyingSnapshot || GlobalRemoteApplyActive || string.IsNullOrEmpty(techId) ||
                techId.Length > 1024) return;
            try
            {
                // Freeze roots before callback-capable host/session lookup.
                var scope = new ObservedTechUnlockScope(this);
                if (!TryGetSnapshotSender(sender, out var binding)) return;
                scope.Binding = binding;
                if (!scope.IsStillBound()) return;
                var tech = scope.Balance.GetDataOrNull<TechDefinition>(techId);
                if (tech == null || !scope.IsStillBound() || scope.Save.unlocked_techs == null) return;
                // Optimistic local membership is ONLY a no-popup hint. It never
                // confirms a snapshot or installs/grants any progression.
                if (scope.Save.unlocked_techs.Contains(techId) ||
                    HasPresentedRemoteUnlock(scope.Save, techId)) return;
                float now = Time.realtimeSinceStartup;
                if (float.IsNaN(now) || float.IsInfinity(now)) return;
                for (int i = observedTechUnlocks.Count - 1; i >= 0; i--)
                {
                    var old = observedTechUnlocks[i];
                    if (!old.Scope.IsStillBound() || now >= old.ExpiresAt)
                        observedTechUnlocks.RemoveAt(i);
                    else if (old.TechId == techId) return;
                }
                if (observedTechUnlocks.Count >= MaximumObservedTechUnlocks)
                {
                    WarnSnapshot("Technology popup backlog is full; state still recovers through host snapshots.");
                    return;
                }
                observedTechUnlocks.Add(new ObservedTechUnlock
                {
                    Scope = scope, TechId = techId, ExpiresAt = now + ObservedTechUnlockLifetime
                });
            }
            catch (Exception ex) { WarnSnapshot("Could not queue technology presentation: " + ex.Message); }
        }

        // Called only after the real snapshot adapter has published and committed
        // its cursor. This marks UI hints, with no Unity callbacks or state writes.
        private void ConfirmObservedTechUnlocks(ActorOperationSessionBinding binding,
            GameSave save, TechSnapshot snapshot)
        {
            if (observedTechUnlocks.Count == 0) return;
            var unlocked = snapshot.CopyStrings(TechSnapshotCodec.UnlockedTechs);
            foreach (var pending in observedTechUnlocks)
            {
                if (ReferenceEquals(pending.Scope.Save, save) && pending.Scope.IsPassivelyBound() &&
                    SameSnapshotSession(pending.Scope.Binding, binding))
                    pending.ConfirmedSequence = unlocked.Contains(pending.TechId) ? snapshot.Sequence : 0;
            }
        }

        private void PumpObservedTechUnlocks()
        {
            if (pumpingObservedTechUnlocks || observedTechUnlocks.Count == 0 ||
                applyingSnapshot || GlobalRemoteApplyActive) return;
            float now = Time.realtimeSinceStartup;
            if (float.IsNaN(now) || float.IsInfinity(now) || now < nextObservedTechUnlockPump) return;
            nextObservedTechUnlockPump = now + ObservedTechUnlockPumpInterval;
            pumpingObservedTechUnlocks = true;
            try
            {
                foreach (var pending in observedTechUnlocks.ToArray())
                {
                    var scope = pending.Scope;
                    if (!observedTechUnlocks.Contains(pending)) continue;
                    if (!scope.IsStillBound() || now >= pending.ExpiresAt ||
                        HasPresentedRemoteUnlock(scope.Save, pending.TechId))
                    {
                        observedTechUnlocks.Remove(pending);
                        continue;
                    }
                    ulong sequence = pending.ConfirmedSequence;
                    if (sequence == 0 || sequence != lastAppliedSnapshot ||
                        !SameSnapshotSession(snapshotBinding, scope.Binding)) continue;
                    var popup = GUIElements.me?.tech_dialog;
                    // Includes native purchases and item-list windows which do
                    // not participate in sharedTechPopupOpen.
                    if (popup == null || popup.is_shown) continue;
                    var membership = scope.Save.unlocked_techs;
                    if (membership == null || !membership.Contains(pending.TechId)) continue;
                    var tech = scope.Balance.GetDataOrNull<TechDefinition>(pending.TechId);
                    if (tech == null || !scope.IsStillBound() || !scope.IsCurrent() ||
                        !observedTechUnlocks.Contains(pending) || pending.ConfirmedSequence != sequence ||
                        lastAppliedSnapshot != sequence || !ReferenceEquals(scope.Save.unlocked_techs, membership) ||
                        !membership.Contains(pending.TechId) || !ReferenceEquals(GUIElements.me?.tech_dialog, popup) ||
                        popup.is_shown || !scope.IsPassivelyBound()) continue;

                    // Reserve before native UI callbacks. No retry may reexecute
                    // a script (even if UI throws); no UI runs in snapshot apply.
                    observedTechUnlocks.Remove(pending);
                    RememberPresentedRemoteUnlock(scope.Save, pending.TechId);
                    applyingRemoteTechPresentation = true;
                    remoteTechPresentationActive = true;
                    try { popup.Open(tech, null, true, false, false, true); }
                    finally
                    {
                        // A callback can replace the lifetime and its flags.
                        if (scope.IsSameLifetime())
                        {
                            applyingRemoteTechPresentation = false;
                            remoteTechPresentationActive = sharedTechPopupOpen;
                        }
                    }
                    break; // At most one popup per bounded pump.
                }
            }
            catch (Exception ex) { WarnSnapshot("Technology popup could not be displayed: " + ex.Message); }
            finally { pumpingObservedTechUnlocks = false; }
        }
    }
}
