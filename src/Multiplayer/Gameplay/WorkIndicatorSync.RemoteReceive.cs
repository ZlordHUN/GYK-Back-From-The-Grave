using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public sealed partial class WorkIndicatorSync
    {
        private sealed class ParsedIndicatorFrame
        {
            public byte Version;
            public uint Sequence;
            public IndicatorState State;
        }

        private sealed class RemoteIndicatorReceiveTicket
        {
            public PeerSessionKey Key;
            public uint Sequence;
        }

        private readonly Dictionary<ulong, RemoteIndicatorReceiveTicket>
            acceptedRemoteIndicatorTickets =
                new Dictionary<ulong, RemoteIndicatorReceiveTicket>();

        /// <summary>
        /// The acceptance tickets as a store the shared hub can release. A ticket
        /// is filed under the admission it was accepted for, so a departure
        /// releases the ticket of the admission it ended, or an older one, and a
        /// newer admission's ticket stays. It covers a ticket whose view never
        /// installed too: that ticket has no view for the view table's release to
        /// find, and a departed peer's stranded ticket would take one of the few
        /// slots a new peer needs.
        ///
        /// Releasing a ticket asks no one: it calls neither the hub nor the view
        /// table, so a hub release that reaches this store cannot reach back into
        /// the hub.
        /// </summary>
        private sealed class RemoteIndicatorTicketRecords : IPeerSessionRecords
        {
            private readonly WorkIndicatorSync owner;

            internal RemoteIndicatorTicketRecords(WorkIndicatorSync owner)
            {
                this.owner = owner;
            }

            public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                if (steamId == 0UL)
                    return 0;

                return owner.acceptedRemoteIndicatorTickets.Remove(steamId) ? 1 : 0;
            }

            public int ReleaseAll(PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                int count = owner.acceptedRemoteIndicatorTickets.Count;
                owner.acceptedRemoteIndicatorTickets.Clear();
                return count;
            }

            /// <summary>
            /// Release the tickets whose key the caller no longer recognises. The
            /// caller is asked about every ticket before any is removed, so a
            /// predicate that throws releases nothing. The predicate is other code
            /// and may file a ticket itself: only a ticket that is still the very
            /// one it was asked about is released, so one filed in its place while
            /// the sweep was asking is kept.
            /// </summary>
            public int ReleaseStale(
                Func<PeerSessionKey, bool> isCurrent,
                PeerRecordReleaseReason reason)
            {
                if (isCurrent == null)
                    throw new ArgumentNullException(nameof(isCurrent));
                PeerRecordReleaseReasons.Require(reason, nameof(reason));

                var asked = new List<KeyValuePair<ulong, RemoteIndicatorReceiveTicket>>(
                    owner.acceptedRemoteIndicatorTickets);
                asked.Sort((left, right) => left.Key.CompareTo(right.Key));
                var victims = new List<KeyValuePair<ulong, RemoteIndicatorReceiveTicket>>();
                for (int i = 0; i < asked.Count; i++)
                {
                    if (!isCurrent(asked[i].Value.Key))
                        victims.Add(asked[i]);
                }

                int released = 0;
                for (int i = 0; i < victims.Count; i++)
                {
                    if (owner.acceptedRemoteIndicatorTickets.TryGetValue(
                            victims[i].Key,
                            out RemoteIndicatorReceiveTicket held) &&
                        ReferenceEquals(held, victims[i].Value))
                    {
                        owner.acceptedRemoteIndicatorTickets.Remove(victims[i].Key);
                        released++;
                    }
                }

                return released;
            }
        }

        private void ReceiveRemoteIndicator(CSteamID sender, byte[] payload)
        {
            if (!IsSyncEnabled || !IsOnline || !IsStateReceiverReady ||
                sender == CSteamID.Nil || payload == null ||
                payload.Length == 0 || payload.Length > MaxPayloadBytes)
            {
                return;
            }

            try
            {
                if (!RemoteWorkIndicatorFrameCodec.TryDecode(
                        payload, out RemoteWorkIndicatorFrame decoded) ||
                    (decoded.Kind != (byte)IndicatorKind.HpProgress &&
                     decoded.Kind != (byte)IndicatorKind.CraftingProgress) ||
                    decoded.ActorSteamId != sender.m_SteamID ||
                    sender == SteamUser.GetSteamID())
                {
                    return;
                }

                object sequenceOperation = CaptureSyncSequenceOperation();
                if (sequenceOperation == null ||
                    !IsSyncSequenceOperationCurrent(sequenceOperation))
                {
                    return;
                }

                var frame = new ParsedIndicatorFrame
                {
                    Version = decoded.Version,
                    Sequence = decoded.Sequence,
                    State = new IndicatorState
                    {
                        Sequence = decoded.Sequence,
                        ActorSteamId = decoded.ActorSteamId,
                        Active = decoded.Active,
                        TargetUniqueId = decoded.TargetUniqueId,
                        TargetObjId = decoded.TargetObjId,
                        TargetCustomTag = decoded.TargetCustomTag,
                        TargetPosition = new Vector3(
                            decoded.TargetX, decoded.TargetY, decoded.TargetZ),
                        Kind = (IndicatorKind)decoded.Kind,
                        Progress = decoded.Progress,
                        WorkId = decoded.WorkId,
                        Resumable = decoded.Resumable
                    }
                };

                if (!TryCaptureRemoteIndicatorBinding(
                        sender, frame.State, null, sequenceOperation,
                        out RemoteIndicatorBinding beforeResolve))
                {
                    return;
                }

                WorldGameObject target = ResolveTarget(frame.State);
                if (!IsBindingCurrent(beforeResolve, sequenceOperation))
                    return;

                if (target != null &&
                    (target.unique_id != frame.State.TargetUniqueId ||
                     target.obj_id != frame.State.TargetObjId ||
                     target.is_removed))
                {
                    return;
                }

                if (!TryCaptureRemoteIndicatorBinding(
                        sender, frame.State, target, sequenceOperation,
                        out RemoteIndicatorBinding binding) ||
                    !SameBindingEnvironment(beforeResolve, binding) ||
                    !IsBindingCurrent(binding, sequenceOperation))
                {
                    return;
                }

                if (frame.Version == LegacyPayloadVersion &&
                    frame.State.Kind == IndicatorKind.CraftingProgress &&
                    string.IsNullOrEmpty(frame.State.WorkId))
                {
                    frame.State.WorkId = GetWorkId(target,
                        frame.State.Kind);
                    if (!IsBindingCurrent(binding, sequenceOperation))
                        return;
                }

                if (frame.Version == LegacyPayloadVersion &&
                    !frame.State.Active)
                {
                    frame.State.Resumable = IsTargetResumable(
                        target,
                        frame.State.Kind,
                        frame.State.WorkId);
                    if (!IsBindingCurrent(binding, sequenceOperation))
                        return;
                }

                object acceptance = CaptureSequenceAcceptance(
                    frame.Sequence, sender);
                if (acceptance == null ||
                    !IsBindingCurrent(binding, sequenceOperation) ||
                    !CommitSequenceAcceptance(acceptance))
                {
                    return;
                }

                frame.State.Sequence = frame.Sequence;
                binding = BindStateIdentity(binding, frame.State);
                if (!TryPublishRemoteIndicatorTicket(
                        binding.Key, frame.Sequence,
                        out RemoteIndicatorReceiveTicket ticket))
                {
                    return;
                }
                if (!TryInstallRemoteIndicator(binding, frame.State,
                        sequenceOperation, ticket,
                        Time.realtimeSinceStartup,
                        out RemoteIndicatorView view))
                {
                    return;
                }

                binding = view.Binding;
                if (!IsRemoteIndicatorTicketCurrent(ticket))
                    return;
                try
                {
                    ApplyRemoteLegacyProgress(
                        view, binding, frame.State, sequenceOperation, ticket);
                }
                finally
                {
                    if (!frame.State.Active &&
                        IsRemoteIndicatorTicketCurrent(
                            view, binding, frame.State,
                            sequenceOperation, ticket))
                    {
                        RemoteViews.Release(binding.Key,
                            PeerRecordReleaseReason.Completed);
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Error processing a remote indicator: {ex.Message}");
            }
        }

        private bool TryInstallRemoteIndicator(
            RemoteIndicatorBinding incomingBinding,
            IndicatorState state,
            object sequenceOperation,
            RemoteIndicatorReceiveTicket ticket,
            double now,
            out RemoteIndicatorView view)
        {
            view = null;
            if (incomingBinding == null || state == null ||
                !incomingBinding.Key.IsValid ||
                !IsRemoteIndicatorTicketCurrent(ticket) ||
                !IsBindingCurrent(incomingBinding, sequenceOperation) ||
                !IsRemoteIndicatorTicketCurrent(ticket))
            {
                return false;
            }

            if (RemoteViews.TryGetBySteamId(
                    incomingBinding.Key.SteamId,
                    out PeerSessionKey existingKey,
                    out RemoteIndicatorView existing))
            {
                if (existingKey == incomingBinding.Key && existing != null &&
                    !existing.Retired)
                {
                    IndicatorState incumbentState = existing.State;
                    RemoteIndicatorBinding incumbentBinding = existing.Binding;
                    RemoteIndicatorReceiveTicket incumbentTicket =
                        existing.ReceiveTicket;
                    bool sameBinding = SameBinding(
                        incumbentBinding, incomingBinding);
                    if (!IsRemoteIndicatorTicketCurrent(ticket) ||
                        !IsRemoteIndicatorViewSnapshotHeld(
                            incomingBinding.Key, existing, incumbentState,
                            incumbentBinding, incumbentTicket) ||
                        !IsSyncSequenceOperationCurrent(sequenceOperation))
                    {
                        return false;
                    }

                    bool currentBinding = IsBindingCurrent(
                        incomingBinding, sequenceOperation);
                    if (!currentBinding ||
                        !IsRemoteIndicatorTicketCurrent(ticket) ||
                        !IsRemoteIndicatorViewSnapshotHeld(
                            incomingBinding.Key, existing, incumbentState,
                            incumbentBinding, incumbentTicket))
                    {
                        return false;
                    }

                    if (!sameBinding)
                    {
                        RetireRemoteBubble(existing);
                        existing.Binding = incomingBinding;
                        existing.BubbleStage = RemoteBubbleStage.None;
                    }

                    existing.State = state;
                    existing.ReceiveTicket = ticket;
                    existing.Retired = false;
                    if (!RemoteViews.TrySetExpiry(
                            incomingBinding.Key,
                            now + RemoteTimeoutSeconds))
                    {
                        RemoteViews.Release(incomingBinding.Key,
                            PeerRecordReleaseReason.SceneTransition);
                        return false;
                    }

                    view = existing;
                    return IsRemoteIndicatorRecordCurrent(
                        incomingBinding.Key, existing, state,
                        existing.Binding, ticket);
                }

                if (existing != null)
                {
                    // A successfully admitted newer session incarnation owns
                    // this peer key now; retire only the exact previous entry.
                    RemoteViews.Release(existingKey,
                        PeerRecordReleaseReason.SceneTransition);
                    if (!IsRemoteIndicatorTicketCurrent(ticket))
                        return false;
                }
            }

            var offered = new RemoteIndicatorView
            {
                State = state,
                Binding = incomingBinding,
                ReceiveTicket = ticket
            };
            if (!RemoteViews.TryAdd(
                    incomingBinding.Key,
                    offered,
                    now + RemoteTimeoutSeconds,
                    out PeerRecordAddResult result))
            {
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Refused remote indicator record for " +
                    $"{incomingBinding.Key.SteamId}: {result}");
                return false;
            }

            if (!IsRemoteIndicatorRecordCurrent(
                    incomingBinding.Key, offered, state,
                    incomingBinding, ticket))
            {
                if (RemoteViews.TryGet(
                        incomingBinding.Key, out RemoteIndicatorView current) &&
                    ReferenceEquals(current, offered))
                {
                    RemoteViews.Release(incomingBinding.Key,
                        PeerRecordReleaseReason.SceneTransition);
                }
                return false;
            }

            view = offered;
            return true;
        }

        private void ApplyRemoteLegacyProgress(
            RemoteIndicatorView view,
            RemoteIndicatorBinding binding,
            IndicatorState state,
            object sequenceOperation,
            RemoteIndicatorReceiveTicket ticket)
        {
            Func<bool> current = () =>
                IsRemoteIndicatorTicketCurrent(
                    view, binding, state, sequenceOperation, ticket);

            if (!current())
                return;

            // While this player works a station that takes a lease, a craft
            // report from another player changes neither the record nor the
            // station's progress.
            if (state.Kind == IndicatorKind.CraftingProgress &&
                IsLocalCraftWork(binding.WorkTarget))
            {
                return;
            }

            // The reporter is the validated binding key: its actor, session and
            // admission were checked above before this report may move a record.
            RememberSharedProgress(
                state,
                binding.WorkTarget,
                localReport: false,
                contributor: new WorkstationHolder(
                    binding.Key.SteamId,
                    binding.Key.SessionGeneration,
                    binding.Key.AdmissionGeneration),
                leaseIsCurrent: current);
            if (!current())
                return;

            if (state.Resumable)
            {
                RestoreSharedProgress(
                    binding.WorkTarget,
                    state.Kind,
                    state.WorkId,
                    current);
            }

            current();
        }

        private bool IsRemoteIndicatorTicketCurrent(
            RemoteIndicatorView view,
            RemoteIndicatorBinding binding,
            IndicatorState state,
            object sequenceOperation,
            RemoteIndicatorReceiveTicket ticket)
        {
            if (!IsRemoteIndicatorRecordCurrent(
                    binding == null ? default(PeerSessionKey) : binding.Key,
                    view, state, binding, ticket) ||
                !IsBindingCurrent(binding, sequenceOperation))
            {
                return false;
            }

            return IsRemoteIndicatorRecordCurrent(
                binding.Key, view, state, binding, ticket);
        }

        private bool TryPublishRemoteIndicatorTicket(
            PeerSessionKey key,
            uint sequence,
            out RemoteIndicatorReceiveTicket ticket)
        {
            ticket = null;
            if (!key.IsValid)
                return false;

            if (acceptedRemoteIndicatorTickets.TryGetValue(
                    key.SteamId, out RemoteIndicatorReceiveTicket incumbent))
            {
                if (incumbent.Key != key &&
                    !key.IsNewerIncarnationOf(incumbent.Key))
                {
                    return false;
                }
            }
            else if (acceptedRemoteIndicatorTickets.Count >=
                MaxRemoteIndicatorRecords)
            {
                return false;
            }

            ticket = new RemoteIndicatorReceiveTicket
            {
                Key = key,
                Sequence = sequence
            };
            acceptedRemoteIndicatorTickets[key.SteamId] = ticket;
            return true;
        }

        private bool IsRemoteIndicatorTicketCurrent(
            RemoteIndicatorReceiveTicket ticket)
        {
            return ticket != null &&
                acceptedRemoteIndicatorTickets.TryGetValue(
                    ticket.Key.SteamId,
                    out RemoteIndicatorReceiveTicket current) &&
                ReferenceEquals(current, ticket) && current.Key == ticket.Key;
        }

        private bool IsRemoteIndicatorRecordCurrent(
            PeerSessionKey key,
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            RemoteIndicatorReceiveTicket ticket)
        {
            return view != null && state != null && binding != null &&
                key.IsValid && binding.Key == key &&
                IsRemoteIndicatorTicketCurrent(ticket) &&
                ticket.Key == key && ticket.Sequence == state.Sequence &&
                RemoteViews.TryGet(key, out RemoteIndicatorView held) &&
                ReferenceEquals(held, view) && !view.Retired &&
                ReferenceEquals(view.State, state) &&
                ReferenceEquals(view.Binding, binding) &&
                ReferenceEquals(view.ReceiveTicket, ticket);
        }

        private bool IsRemoteIndicatorViewSnapshotHeld(
            PeerSessionKey key,
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            RemoteIndicatorReceiveTicket ticket)
        {
            return key.IsValid && view != null && state != null &&
                binding != null && ticket != null &&
                binding.Key == key && ticket.Key == key &&
                RemoteViews.TryGet(key, out RemoteIndicatorView held) &&
                ReferenceEquals(held, view) && !view.Retired &&
                ReferenceEquals(view.State, state) &&
                ReferenceEquals(view.Binding, binding) &&
                ReferenceEquals(view.ReceiveTicket, ticket);
        }

        private bool TryCaptureRemoteIndicatorBinding(
            CSteamID sender,
            IndicatorState state,
            WorldGameObject workTarget,
            object sequenceOperation,
            out RemoteIndicatorBinding binding)
        {
            binding = null;
            if (sender == CSteamID.Nil || state == null ||
                state.ActorSteamId != sender.m_SteamID ||
                sender == SteamUser.GetSteamID() ||
                sequenceOperation == null || !IsSyncEnabled ||
                !isActiveAndEnabled || !IsStateReceiverReady ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !SteamIdCharacterResolver.TryResolve(
                    sender, out SteamIdCharacterHandle actorHandle, out _) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    actorHandle, out CharacterActorContext actorContext, out _) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    actorContext, out PeerSessionKey key) ||
                key.SteamId != sender.m_SteamID)
            {
                return false;
            }

            if (!actorContext.TryEnter(
                    out CharacterActorScope actorScope, out _))
            {
                return false;
            }
            using (actorScope)
            {
                if (!ReferenceEquals(actorScope.Handle, actorHandle) ||
                    !IsSyncSequenceOperationCurrent(sequenceOperation))
                    return false;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle localHandle, out _) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    localHandle, out CharacterActorContext localContext, out _) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                localHandle.SteamId == sender.m_SteamID ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    localContext, out PeerSessionKey localKey) ||
                localKey.SessionGeneration != key.SessionGeneration)
            {
                return false;
            }

            if (!localContext.TryEnter(
                    out CharacterActorScope localScope, out _))
            {
                return false;
            }
            using (localScope)
            {
                if (!ReferenceEquals(localScope.Handle, localHandle) ||
                    !IsSyncSequenceOperationCurrent(sequenceOperation))
                    return false;
            }

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out object worldNamespace, out ulong worldGeneration) ||
                worldNamespace == null || worldGeneration == 0UL ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
            {
                return false;
            }

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || lobby.CurrentLobbyID == CSteamID.Nil)
                return false;

            MainGame game = MainGame.me;
            if (!MainGame.game_started || game == null || game.save == null ||
                game.save_slot == null || game.world_root == null ||
                game.player == null || game.player_char == null ||
                game.gui_cam == null || game.world_cam == null)
            {
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.TryCaptureRemotePresentationTarget(
                    sender, out RemotePlayerPresentationTarget avatar) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                avatar.Actor != sender || avatar.Key != key ||
                !ReferenceEquals(avatar.ManagerIdentity, online) ||
                avatar.Player == null || avatar.WorldObject == null ||
                avatar.Character == null ||
                ReferenceEquals(avatar.Player, game.player_char?.player) ||
                ReferenceEquals(avatar.WorldObject, game.player) ||
                ReferenceEquals(avatar.Character, game.player_char))
            {
                return false;
            }

            Transform actorAnchor = avatar.WorldObject.bubble_pos_tf;
            if (actorAnchor == null ||
                ReferenceEquals(actorAnchor, game.player?.bubble_pos_tf) ||
                (!ReferenceEquals(actorAnchor, avatar.WorldObject.transform) &&
                 !actorAnchor.IsChildOf(avatar.WorldObject.transform)))
                return false;

            GUIElements gui = GUIElements.me;
            InteractionBubbleGUI template = gui?.interaction_bubble;
            WidgetsBubbleGUI bubbleWidgets = gui?.bubble_widgets_container;
            if (gui == null || !ReferenceEquals(game.gui_elements, gui) ||
                template == null || bubbleWidgets == null ||
                template.gameObject == null ||
                template.gameObject.activeSelf ||
                !RemoteBubbleNativeBindings.TryReadNativePrefabObject(
                    out GameObject nativePrefabObject) ||
                !RemoteBubbleNativeBindings.IsReady(
                    template, true, true, expectedProgressPrefab: null) ||
                !RemoteBubbleNativeBindings.TryGetProgressWidgetPrefab(
                    bubbleWidgets, out BubbleWidgetBase progressPrefab) ||
                !RemoteBubbleNativeBindings.TryReadAvailable(out _))
            {
                return false;
            }

            Transform bubbleParent = template.transform.parent;
            if (bubbleParent == null)
                return false;

            WGORegistry registry = WGORegistry.Instance;
            if (workTarget != null &&
                (workTarget.is_removed ||
                 workTarget.unique_id != state.TargetUniqueId ||
                 workTarget.obj_id != state.TargetObjId || registry == null ||
                 !registry.IsCurrentRegistration(
                     workTarget, state.TargetUniqueId)))
            {
                return false;
            }

            CraftComponent targetCraft = workTarget?.components?.craft;

            binding = new RemoteIndicatorBinding
            {
                Actor = sender,
                ReceiverSubscriptionCycle = StateReceiverSubscriptionCycle,
                ActorContext = actorContext,
                ActorHandle = actorHandle,
                Key = key,
                LocalActorContext = localContext,
                LocalActorHandle = localHandle,
                Transport = transport,
                WorldNamespace = worldNamespace,
                WorldGeneration = worldGeneration,
                Lobby = lobby,
                LobbyId = lobby.CurrentLobbyID,
                Online = online,
                Avatar = avatar,
                Game = game,
                SaveIdentity = game.save,
                SaveSlotIdentity = game.save_slot,
                WorldRoot = game.world_root,
                LocalPlayer = MainGame.me.player_char?.player,
                LocalCharacter = game.player_char,
                Registry = registry,
                GuiElements = gui,
                BubbleWidgetsContainer = bubbleWidgets,
                Template = template,
                NativePrefabObject = nativePrefabObject,
                BubbleParent = bubbleParent,
                GuiCamera = game.gui_cam,
                WorldCamera = game.world_cam,
                ProgressWidgetPrefab = progressPrefab,
                WorkTarget = workTarget,
                WorkTargetTransform = workTarget?.transform,
                WorkTargetComponents = workTarget?.components,
                WorkTargetHp = workTarget?.components?.hp,
                WorkTargetCraft = workTarget?.components?.craft,
                WorkTargetDefinition = workTarget?.obj_def,
                WorkTargetCurrentCraft = targetCraft?.current_craft,
                WorkTargetCurrentCraftId = targetCraft?.current_craft?.id ??
                    string.Empty,
                WorkTargetIsCrafting = targetCraft?.is_crafting ?? false,
                TargetUniqueId = state.TargetUniqueId,
                TargetObjId = state.TargetObjId,
                TargetCustomTag = state.TargetCustomTag,
                Kind = state.Kind,
                WorkId = state.WorkId,
                ActorAnchor = actorAnchor
            };

            return IsBindingCurrent(binding, sequenceOperation);
        }

        private static RemoteIndicatorBinding BindStateIdentity(
            RemoteIndicatorBinding binding,
            IndicatorState state)
        {
            if (binding == null || state == null)
                return binding;
            binding.TargetUniqueId = state.TargetUniqueId;
            binding.TargetObjId = state.TargetObjId;
            binding.TargetCustomTag = state.TargetCustomTag;
            binding.Kind = state.Kind;
            binding.WorkId = state.WorkId ?? string.Empty;
            return binding;
        }

        private static bool SameBindingEnvironment(
            RemoteIndicatorBinding left,
            RemoteIndicatorBinding right)
        {
            return left != null && right != null &&
                left.Key == right.Key && left.Actor == right.Actor &&
                ReferenceEquals(left.ReceiverSubscriptionCycle,
                    right.ReceiverSubscriptionCycle) &&
                left.ActorContext.IsSameCurrentAdmissionAs(right.ActorContext) &&
                left.LocalActorContext.IsSameCurrentAdmissionAs(
                    right.LocalActorContext) &&
                ReferenceEquals(left.ActorHandle, right.ActorHandle) &&
                ReferenceEquals(left.LocalActorHandle, right.LocalActorHandle) &&
                ReferenceEquals(left.Transport, right.Transport) &&
                ReferenceEquals(left.WorldNamespace, right.WorldNamespace) &&
                left.WorldGeneration == right.WorldGeneration &&
                ReferenceEquals(left.Lobby, right.Lobby) &&
                left.LobbyId == right.LobbyId &&
                ReferenceEquals(left.Online, right.Online) &&
                SameAvatar(left.Avatar, right.Avatar) &&
                ReferenceEquals(left.Game, right.Game) &&
                ReferenceEquals(left.SaveIdentity, right.SaveIdentity) &&
                ReferenceEquals(left.SaveSlotIdentity, right.SaveSlotIdentity) &&
                ReferenceEquals(left.WorldRoot, right.WorldRoot) &&
                ReferenceEquals(left.LocalPlayer, right.LocalPlayer) &&
                ReferenceEquals(left.LocalCharacter, right.LocalCharacter) &&
                ReferenceEquals(left.Registry, right.Registry) &&
                ReferenceEquals(left.GuiElements, right.GuiElements) &&
                ReferenceEquals(left.BubbleWidgetsContainer,
                    right.BubbleWidgetsContainer) &&
                ReferenceEquals(left.Template, right.Template) &&
                ReferenceEquals(left.BubbleParent, right.BubbleParent) &&
                ReferenceEquals(left.GuiCamera, right.GuiCamera) &&
                ReferenceEquals(left.WorldCamera, right.WorldCamera) &&
                ReferenceEquals(left.ProgressWidgetPrefab,
                    right.ProgressWidgetPrefab) &&
                ReferenceEquals(left.ActorAnchor, right.ActorAnchor);
        }

        private static bool SameBinding(
            RemoteIndicatorBinding left,
            RemoteIndicatorBinding right)
        {
            return SameBindingEnvironment(left, right) &&
                ReferenceEquals(left.WorkTarget, right.WorkTarget) &&
                ReferenceEquals(left.WorkTargetTransform,
                    right.WorkTargetTransform) &&
                ReferenceEquals(left.WorkTargetComponents,
                    right.WorkTargetComponents) &&
                ReferenceEquals(left.WorkTargetHp, right.WorkTargetHp) &&
                ReferenceEquals(left.WorkTargetCraft, right.WorkTargetCraft) &&
                ReferenceEquals(left.WorkTargetDefinition,
                    right.WorkTargetDefinition) &&
                ReferenceEquals(left.WorkTargetCurrentCraft,
                    right.WorkTargetCurrentCraft) &&
                left.WorkTargetCurrentCraftId ==
                    right.WorkTargetCurrentCraftId &&
                left.WorkTargetIsCrafting == right.WorkTargetIsCrafting &&
                left.TargetUniqueId == right.TargetUniqueId &&
                left.TargetObjId == right.TargetObjId &&
                left.TargetCustomTag == right.TargetCustomTag &&
                left.Kind == right.Kind && left.WorkId == right.WorkId;
        }

    }
}
