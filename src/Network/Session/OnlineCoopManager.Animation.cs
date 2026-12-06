using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private static readonly FieldInfo AnimationGlobalStateField = typeof(BaseCharacterComponent)
            .GetField("_global_state", BindingFlags.Instance | BindingFlags.NonPublic);
        private sealed class LocalAnimationIntent { internal int State, Item; }
        private sealed class LocalAnimationSource
        {
            internal PlayerComponent Player;
            internal BaseCharacterComponent Character;
            internal Func<bool> Current;
            internal Func<bool> NativeCurrent;
            internal LocalAnimationIntent Intent;
            internal object NativeOperation;
            internal bool PendingReliable = true;
            internal int AttemptFrame = int.MinValue;
            internal double RetryAt;
        }
        private sealed class AnimationChangeLease
        {
            internal LocalAnimationSource Source;
            internal LocalAnimationIntent Intent;
            internal SteamP2PManager Transport;
            internal object NativeOperation;
        }
        private LocalAnimationSource localAnimationSource;
        internal void ResetAnimationPublication()
        {
            var previous = localAnimationSource;
            localAnimationSource = null;
            // A remote roster change also resets movement reception. Preserve an
            // explicit local tool stop when this exact native actor/world survives,
            // but issue a new intent/source identity so captured work is revoked.
            if (previous != null && previous.NativeCurrent())
            {
                var replacement = GetLocalAnimationSource();
                if (replacement != null) replacement.Intent = new LocalAnimationIntent
                    { State = previous.Intent.State, Item = previous.Intent.Item };
            }
        }

        private static bool TryReadNativeAnimation(BaseCharacterComponent character, out int state, out int item)
        {
            state = item = 0;
            if (character == null) return false;
            state = (int)character.anim_state;
            item = (int)ItemDefinition.ItemType.None;
            if (state == (int)CharAnimState.Tool)
            {
                if (AnimationGlobalStateField == null) return false;
                item = (int)AnimationGlobalStateField.GetValue(character) - 100;
            }
            return PlayerMovementMessage.IsValidPose(state, item);
        }

        private LocalAnimationSource GetLocalAnimationSource()
        {
            if (localAnimationSource != null && localAnimationSource.Current()) return localAnimationSource;
            var previous = localAnimationSource;
            var retained = previous != null && previous.NativeCurrent() ? previous.Intent : null;
            localAnimationSource = null;
            var player = localPlayer;
            var wgo = player?.wgo;
            var components = wgo?.components;
            var character = components?.character;
            var game = MainGame.me;
            var gameCharacter = game?.player_char;
            var save = game?.save;
            var data = wgo?.data;
            var root = game?.world_root;
            var map = save?.map;
            var objects = WorldMap.objs;
            var lifetime = movementReceiverLifetime;
            bool NativeCurrent() => ReferenceEquals(Instance, this) && IsOnlineCoopEnabled && MainGame.game_started &&
                ReferenceEquals(localPlayer, player) &&
                MovementObjectAlive(player) && MovementObjectAlive(wgo) && character != null && components != null &&
                ReferenceEquals(player.wgo, wgo) && ReferenceEquals(wgo.components, components) &&
                ReferenceEquals(components.character, character) && ReferenceEquals(wgo.data, data) && data != null &&
                MovementObjectAlive(game) && ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.player, wgo) &&
                ReferenceEquals(game.player_char, gameCharacter) && ReferenceEquals(gameCharacter, character) &&
                save != null && ReferenceEquals(game.save, save) && root != null && ReferenceEquals(game.world_root, root) &&
                map != null && ReferenceEquals(save.map, map) && objects != null && ReferenceEquals(WorldMap.objs, objects);
            bool Current() => NativeCurrent() && ReferenceEquals(movementReceiverLifetime, lifetime);
            if (!Current() || !TryReadNativeAnimation(character, out int state, out int item) || !Current()) return null;
            NormalizeAnimationPose(ref state, ref item);
            return localAnimationSource = new LocalAnimationSource { Player = player, Character = character,
                Current = Current, NativeCurrent = NativeCurrent,
                Intent = new LocalAnimationIntent { State = retained?.State ?? state, Item = retained?.Item ?? item } };
        }

        private static void NormalizeAnimationPose(ref int state, ref int item)
        {
            // Locomotion has its own moving flag, not a reliable action per step.
            if (state == (int)CharAnimState.Walking) state = (int)CharAnimState.Idle;
            if (state != (int)CharAnimState.Tool) item = (int)ItemDefinition.ItemType.None;
        }

        private bool IsAnimationIntentCurrent(LocalAnimationSource source, LocalAnimationIntent intent) =>
            source != null && ReferenceEquals(localAnimationSource, source) &&
            ReferenceEquals(source.Intent, intent) && source.Current();

        internal bool TryGetLocalAnimationPose(out int animationState, out int itemType,
            out object actionIntent, out Func<bool> current)
        {
            animationState = itemType = 0; actionIntent = null; current = null;
            try
            {
                var source = GetLocalAnimationSource();
                if (source == null || !TryReadNativeAnimation(source.Character, out int rawState, out int rawItem)) return false;
                var intent = source.Intent;
                animationState = intent.State; itemType = intent.Item; actionIntent = intent;
                current = () => IsAnimationIntentCurrent(source, intent) &&
                    TryReadNativeAnimation(source.Character, out int state, out int item) && state == rawState && item == rawItem;
                return current();
            }
            catch (Exception) { return false; }
        }

        internal object CaptureAnimationChange(BaseCharacterComponent character)
        {
            try
            {
                var source = GetLocalAnimationSource();
                if (source == null || !ReferenceEquals(source.Character, character)) return null;
                // Even a nested successful no-op is newer than an outer setter.
                // This token does not create a new wire action or consume sequence.
                source.NativeOperation = new object();
                return new AnimationChangeLease { Source = source, Intent = source.Intent,
                    Transport = SteamP2PManager.Instance, NativeOperation = source.NativeOperation };
            }
            catch (Exception) { return null; }
        }

        internal void CompleteAnimationChange(BaseCharacterComponent character, int state, int itemType,
            object lease, bool runOriginal)
        {
            if (!runOriginal || !(lease is AnimationChangeLease captured)) return;
            try
            {
                if (!IsAnimationIntentCurrent(captured.Source, captured.Intent) ||
                    !ReferenceEquals(captured.Source.NativeOperation, captured.NativeOperation) ||
                    !ReferenceEquals(SteamP2PManager.Instance, captured.Transport) ||
                    !ReferenceEquals(character, captured.Source.Character) ||
                    !PlayerMovementMessage.IsValidPose(state, itemType) ||
                    !TryReadNativeAnimation(character, out int actualState, out int actualItem) || actualState != state ||
                    (state == (int)CharAnimState.Tool && actualItem != itemType)) return;
                ObserveLocalAnimation(captured.Source, state, itemType);
                FlushLocalAnimation(captured.Source);
            }
            catch (Exception) { /* Failed boundaries never acknowledge an intent. */ }
        }

        private static void ObserveLocalAnimation(LocalAnimationSource source, int state, int itemType)
        {
            NormalizeAnimationPose(ref state, ref itemType);
            if (source.Intent.State == state && source.Intent.Item == itemType) return;
            source.Intent = new LocalAnimationIntent { State = state, Item = itemType };
            source.PendingReliable = true;
        }

        internal bool TryPublishAnimationState(int animationState, int itemType)
        {
            try
            {
                var source = GetLocalAnimationSource();
                if (source == null || !PlayerMovementMessage.IsValidPose(animationState, itemType) ||
                    !TryReadNativeAnimation(source.Character, out int state, out int item) || state != animationState ||
                    (state == (int)CharAnimState.Tool && item != itemType)) return false;
                // Compatibility observes a real pose. Explicit tool stop is separate.
                ObserveLocalAnimation(source, animationState, itemType);
                return FlushLocalAnimation(source);
            }
            catch (Exception) { return false; }
        }

        internal object CaptureAnimationToolStop(ToolComponent tool)
        {
            try
            {
                var source = GetLocalAnimationSource();
                if (source == null || tool == null || !ReferenceEquals(source.Player.wgo.components.tool, tool) ||
                    !source.Current()) return null;
                // A stop can occur inside an outer Tool setter before that start
                // was observed. Revoke its lease even if accepted intent is Idle.
                return CaptureAnimationChange(source.Character);
            }
            catch (Exception) { return null; }
        }

        internal void CompleteAnimationToolStop(ToolComponent tool, object lease, bool runOriginal)
        {
            if (!runOriginal || !(lease is AnimationChangeLease captured)) return;
            try
            {
                var source = captured.Source;
                if (!IsAnimationIntentCurrent(source, captured.Intent) ||
                    !ReferenceEquals(source.NativeOperation, captured.NativeOperation) ||
                    !ReferenceEquals(SteamP2PManager.Instance, captured.Transport) ||
                    !ReferenceEquals(source.Player.wgo.components.tool, tool)) return;
                // Vanilla can leave raw anim_state == Tool. This neutral intent
                // survives keepalives until a successful native transition.
                ObserveLocalAnimation(source, (int)CharAnimState.Idle, (int)ItemDefinition.ItemType.None);
                FlushLocalAnimation(source);
            }
            catch (Exception) { }
        }

        private void TickLocalAnimationPublication()
        {
            try { var source = GetLocalAnimationSource(); if (source != null) FlushLocalAnimation(source); }
            catch (Exception) { }
        }

        private bool FlushLocalAnimation(LocalAnimationSource source)
        {
            var intent = source.Intent;
            if (!IsAnimationIntentCurrent(source, intent)) return false;
            if (!source.PendingReliable) return true;
            double now = Time.realtimeSinceStartup;
            if (double.IsNaN(now) || double.IsInfinity(now) || now < 0d ||
                source.AttemptFrame == Time.frameCount || now < source.RetryAt) return false;
            source.AttemptFrame = Time.frameCount;
            source.RetryAt = now + 0.05d;
            var transport = SteamP2PManager.Instance;
            var transform = source.Player.transform;
            var position = transform.position;
            var direction = source.Character.direction;
            var movement = source.Character.movement_dir;
            var nativeState = source.Character.anim_state;
            if (transport == null || !TryGetLocalAnimationPose(out int state, out int item, out object token, out var poseCurrent) ||
                !ReferenceEquals(token, intent)) return false;
            bool Current() => IsAnimationIntentCurrent(source, intent) && poseCurrent() &&
                ReferenceEquals(SteamP2PManager.Instance, transport) && MovementObjectAlive(transform) &&
                ReferenceEquals(source.Player.transform, transform) && transform.position.Equals(position) &&
                source.Character.direction.Equals(direction) && source.Character.movement_dir.Equals(movement) &&
                source.Character.anim_state == nativeState;
            bool moving = nativeState == CharAnimState.Walking && movement.sqrMagnitude > 0.0001f;
            if (!Current() || !transport.TrySendPlayerPose(position, direction, moving, moving ? CalculateSentPositionVelocity(position) : Vector2.zero,
                state, item, intent, Op.PlayerAnimation, Current, out _) || !Current()) return false;
            source.PendingReliable = false;
            source.RetryAt = 0d;
            return true;
        }

        private sealed class OrderedPoseRecord
        {
            internal CSteamID Sender;
            internal PlayerMovementMessage Message;
            internal BaseCharacterComponent Character;
            internal Func<bool> Current;
        }
        // The arbiter decides which lane owns this avatar's pose and what the
        // generic action still has to replay; this file only supplies proofs
        // of currency and performs the native calls.
        private sealed class OrderedPoseSlot
        {
            internal OrderedPoseRecord Latest;
            internal readonly PlayerPresentationArbiter Arbiter = new PlayerPresentationArbiter();
        }
        private readonly ConditionalWeakTable<PlayerComponent, OrderedPoseSlot> orderedPlayerPoses =
            new ConditionalWeakTable<PlayerComponent, OrderedPoseSlot>();

        private void ApplyOrderedPlayerPose(CSteamID sender, PlayerMovementMessage sample, PlayerComponent player,
            BaseCharacterComponent character, Func<bool> current)
        {
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !current() ||
                !TryGetRemotePeerRecord(
                    sender.m_SteamID,
                    out PeerSessionKey peerKey,
                    out SecondaryRemotePeer peer) ||
                !ReferenceEquals(peer.Player, player))
                return;
            var slot = orderedPlayerPoses.GetValue(player, _ => new OrderedPoseSlot());
            var arbiter = slot.Arbiter;
            var record = new OrderedPoseRecord { Sender = sender, Message = sample, Character = character };
            record.Current = () => ReferenceEquals(slot.Latest, record) && current();
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !current()) return;
            // current() just proved the transport admitted this sample as the
            // sender's newest, so the arbiter may restart a retired numbering.
            // Nothing between here and the publication below can call back.
            if (!arbiter.Rebind(sample.LobbyId, sample.HostSteamId, sample.SessionEpoch, sender.m_SteamID,
                    sample.ActorSteamId, sample.SenderNonce, movementReceiverLifetime, character) ||
                arbiter.ObserveAdmittedAction(sample.Sequence, sample.ActionSequence, sample.AnimationState,
                    sample.ItemType, sample.IsMoving) == PresentationObservation.Refused) return;
            slot.Latest = record;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !record.Current()) return;
            var state = (CharAnimState)sample.AnimationState;
            var item = (ItemDefinition.ItemType)sample.ItemType;
            bool active = (state != CharAnimState.Idle && state != CharAnimState.Walking) ||
                arbiter.HasAnimatorGlobal;
            if (!remotePeerRecords.IsCurrent(peerKey, peer) || !current())
                return;
            peer.Animation = state;
            peer.ItemType = item;
            peer.ToolAnimationActive = active;
            peer.ActionExplicitlyStopped = !active;
            TryReplayOrderedPlayerPose(player);
        }

        // Fishing liveness is mirrored into the arbiter as a claim each time the
        // pose is consulted, stamped with the last frame the sender's lane
        // accepted. Formation has no ordered frame (decision QA3), so its claim
        // stays unstamped.
        private void SyncOrderedPoseOwners(PlayerPresentationArbiter arbiter, PlayerComponent player, CSteamID sender)
        {
            if (IsRedEyeFormationPresentationPlayer(player)) arbiter.TryClaim(PresentationOwner.Formation, PoseStamp.Unknown);
            else arbiter.Release(PresentationOwner.Formation);
            if (FishingPresentationSync.Instance?.IsRemoteFishing(sender) == true)
                arbiter.TryClaim(PresentationOwner.Fishing, arbiter.ConfirmStamp(LastFishingStamp(sender)));
            else arbiter.Release(PresentationOwner.Fishing);
        }

        // The pose of the last fishing frame the sender's lane accepted. Without
        // one the claim is unstamped, which the arbiter keeps as it was.
        private static PoseStamp LastFishingStamp(CSteamID sender)
        {
            PoseStamp stamp;
            return FishingPresentationSync.Instance != null &&
                FishingPresentationSync.Instance.TryGetLastAcceptedStamp(sender.m_SteamID, out stamp)
                ? stamp : PoseStamp.Unknown;
        }

        // A raw visual packet has just written sprites and transforms on this
        // avatar. The arbiter judges its stamp against the action now shown. A
        // packet captured under an older action may have brought back the tool
        // or attack sprites of a pose a newer action replaced, so the current
        // owner's pose is applied again at once. The packet itself is never
        // dropped for being old, and no generic replay runs while fishing or
        // the intro formation holds the avatar. The exact peer record, the
        // ordered pose slot and the movement sample it was admitted under must
        // all still be current; anything else leaves the avatar alone.
        internal void AfterRawVisualApplied(CSteamID sender, PoseStamp stamp, bool forceReassert)
        {
            if (sender.m_SteamID == 0UL ||
                !TryGetRemotePeerRecord(sender.m_SteamID, out _, out SecondaryRemotePeer peer) ||
                !IsRemotePeerRecordCurrent(peer))
                return;
            var player = peer.Player;
            if (player == null || !orderedPlayerPoses.TryGetValue(player, out var slot) || slot.Latest == null)
                return;
            var record = slot.Latest;
            if (record.Sender.m_SteamID != sender.m_SteamID || !record.Current()) return;
            var arbiter = slot.Arbiter;
            SyncOrderedPoseOwners(arbiter, player, sender);
            if (!record.Current()) return;
            RawVisualVerdict verdict = arbiter.JudgeRawVisual(arbiter.ConfirmStamp(stamp));
            if (verdict == RawVisualVerdict.Refused ||
                (verdict != RawVisualVerdict.ApplyThenReassert && !forceReassert) ||
                !record.Current())
                return;
            arbiter.MarkGenericDisturbed();
            TryReplayOrderedPlayerPose(player);
        }

        // True includes a suspended ordered owner: never fall through to an
        // older unsequenced cached action while fishing/formation owns the pose.
        private bool TryReplayOrderedPlayerPose(PlayerComponent player)
        {
            if (player == null || !orderedPlayerPoses.TryGetValue(player, out var slot) || slot.Latest == null) return false;
            var record = slot.Latest;
            if (!record.Current()) return true;
            var arbiter = slot.Arbiter;
            SyncOrderedPoseOwners(arbiter, player, record.Sender);
            var character = record.Character;
            if (character == null || !arbiter.MayApplyGeneric(out bool replay) || !replay || !record.Current()) return true;
            int ticket = arbiter.BeginGenericApply();
            if (ticket == 0) return true;
            bool completed = false;
            try
            {
                var state = (CharAnimState)record.Message.AnimationState;
                bool neutral = state == CharAnimState.Idle || state == CharAnimState.Walking;
                character.SetAnimationState(neutral ? (record.Message.IsMoving ? CharAnimState.Walking : CharAnimState.Idle) : state,
                    (ItemDefinition.ItemType)record.Message.ItemType);
                if (!record.Current()) return true;
                if (state == CharAnimState.Tool) character.SetToolGraphics(record.Message.ItemType);
                else if (neutral) ClearRemoteToolGraphics(character);
                if (!record.Current()) return true;
                if (arbiter.HasAnimatorGlobal) character.SetGlobalState(arbiter.AnimatorGlobal);
                if (!record.Current()) return true;
                completed = true;
            }
            finally { arbiter.CompleteGenericApply(ticket, completed); }
            return true;
        }

        private bool HasOrderedPlayerPose(PlayerComponent player) => player != null &&
            orderedPlayerPoses.TryGetValue(player, out var slot) && slot.Latest != null;

        private bool ApplyOrderedParityPresentation(
            PeerSessionKey peerKey,
            SecondaryRemotePeer peerRecord,
            BaseCharacterComponent character,
            int state,
            int item,
            int globalState,
            bool hasOverhead,
            string overheadItemJson,
            PoseStamp transported)
        {
            if (peerRecord == null || peerRecord.Key != peerKey ||
                !IsRemotePeerRecordCurrent(peerRecord))
                return true;
            var player = peerRecord.Player;
            if (player == null || !orderedPlayerPoses.TryGetValue(player, out var slot) || slot.Latest == null) return false;
            var record = slot.Latest;
            WorldGameObject worldObject = player.wgo;
            object components = worldObject?.components;
            if (!ReferenceEquals(record.Character, character) || !record.Current() ||
                !IsRemotePeerPresentationTargetCurrent(
                    peerRecord, player, worldObject, components, character)) return true;
            // Generic parity is unsequenced relative to this stream. It cannot
            // change action/facing. Animator-only states (e.g. prayer -12) remain
            // on the parity lane, and only apply to a matching stationary pose.
            var arbiter = slot.Arbiter;
            SyncOrderedPoseOwners(arbiter, player, peerRecord.SteamID);
            if (!IsRemotePeerPresentationTargetCurrent(
                    peerRecord, player, worldObject, components, character)) return true;
            // The transported stamp is admitted only from the bound sender
            // incarnation; any other stamp is unknown, which is never refused here.
            PoseStamp stamp = arbiter.ConfirmStamp(transported);
            if (arbiter.MayApplyAnimatorGlobal(stamp, state, item, globalState) && record.Current() &&
                arbiter.RecordAnimatorGlobal(stamp, state, item, globalState))
            {
                bool active = arbiter.HasAnimatorGlobal ||
                    (state != (int)CharAnimState.Idle && state != (int)CharAnimState.Walking);
                if (!record.Current() || !IsRemotePeerPresentationTargetCurrent(
                        peerRecord, player, worldObject, components, character))
                    return true;
                peerRecord.ToolAnimationActive = active;
                TryReplayOrderedPlayerPose(player);
            }
            if (record.Current() && IsRemotePeerPresentationTargetCurrent(
                    peerRecord, player, worldObject, components, character))
                ApplyRemoteOverheadItem(character, hasOverhead, overheadItemJson);
            return true;
        }
    }
}
