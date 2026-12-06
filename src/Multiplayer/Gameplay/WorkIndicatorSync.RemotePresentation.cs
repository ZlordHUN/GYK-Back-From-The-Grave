using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public sealed partial class WorkIndicatorSync
    {
        private enum RemoteBubbleStage : byte
        {
            None = 0,
            Copied = 1,
            Shown = 2,
            Linked = 3,
            Aligned = 4
        }

        private sealed class RemoteIndicatorView
        {
            public IndicatorState State;
            public RemoteIndicatorBinding Binding;
            public InteractionBubbleGUI Bubble;
            public WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt BubbleClaim;
            public RemoteBubbleStage BubbleStage;
            public RemoteIndicatorReceiveTicket ReceiveTicket;
            public bool CreatingBubble;
            public bool Retired;
        }

        /// <summary>
        /// A read-only pin for the admitted actor, current world, exact resolved
        /// work target, and the native GUI objects used by one remote indicator.
        /// It does not authorize workstation mutation.
        /// </summary>
        private sealed class RemoteIndicatorBinding
        {
            public CSteamID Actor;
            public object ReceiverSubscriptionCycle;
            public CharacterActorContext ActorContext;
            public SteamIdCharacterHandle ActorHandle;
            public PeerSessionKey Key;
            public CharacterActorContext LocalActorContext;
            public SteamIdCharacterHandle LocalActorHandle;
            public SteamP2PManager Transport;
            public object WorldNamespace;
            public ulong WorldGeneration;
            public SteamLobbyManager Lobby;
            public CSteamID LobbyId;
            public OnlineCoopManager Online;
            public RemotePlayerPresentationTarget Avatar;
            public MainGame Game;
            public object SaveIdentity;
            public object SaveSlotIdentity;
            public Transform WorldRoot;
            public PlayerComponent LocalPlayer;
            public BaseCharacterComponent LocalCharacter;
            public WGORegistry Registry;
            public GUIElements GuiElements;
            public WidgetsBubbleGUI BubbleWidgetsContainer;
            public InteractionBubbleGUI Template;
            public GameObject NativePrefabObject;
            public Transform BubbleParent;
            public Camera GuiCamera;
            public Camera WorldCamera;
            public BubbleWidgetBase ProgressWidgetPrefab;
            public WorldGameObject WorkTarget;
            public Transform WorkTargetTransform;
            public object WorkTargetComponents;
            public HPActionComponent WorkTargetHp;
            public CraftComponent WorkTargetCraft;
            public object WorkTargetDefinition;
            public object WorkTargetCurrentCraft;
            public string WorkTargetCurrentCraftId;
            public bool WorkTargetIsCrafting;
            public long TargetUniqueId;
            public string TargetObjId;
            public string TargetCustomTag;
            public IndicatorKind Kind;
            public string WorkId;
            public Transform ActorAnchor;

            public WorldGameObject BubbleContext => WorkTarget ?? Avatar?.WorldObject;
        }

        private static class RemoteBubbleNativeBindings
        {
            private const BindingFlags InstanceFields = BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic;
            private const BindingFlags StaticFields = BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic;

            private static readonly FieldInfo InitializedField =
                typeof(BaseBubbleGUI).GetField("initialized", InstanceFields);
            private static readonly FieldInfo TransformField =
                typeof(BaseBubbleGUI).GetField("tf", InstanceFields);
            private static readonly FieldInfo PointsField =
                typeof(BaseBubbleGUI).GetField("points", InstanceFields);
            private static readonly FieldInfo CornersField =
                typeof(BaseBubbleGUI).GetField("corners", InstanceFields);
            private static readonly FieldInfo UiTableField =
                typeof(WidgetsBubbleGUI).GetField("ui_table", InstanceFields);
            private static readonly FieldInfo SimpleTableField =
                typeof(WidgetsBubbleGUI).GetField("simple_table", InstanceFields);
            private static readonly FieldInfo WidgetField =
                typeof(WidgetsBubbleGUI).GetField("widget", InstanceFields);
            private static readonly FieldInfo WidgetPrefabsField =
                typeof(WidgetsBubbleGUI).GetField("widget_prefabs", StaticFields);
            private static readonly FieldInfo AvailableField =
                typeof(InteractionBubbleGUI).GetField("_available", StaticFields);
            private static readonly FieldInfo PrefabField =
                typeof(InteractionBubbleGUI).GetField("_prefab", StaticFields);
            private static readonly FieldInfo BubblesField =
                typeof(InteractionBubbleGUI).GetField("_bubbles", StaticFields);

            internal static bool TryReadNativePrefabObject(
                out GameObject prefabObject)
            {
                prefabObject = null;
                if (PrefabField == null ||
                    (PrefabField.FieldType != typeof(GameObject) &&
                     PrefabField.FieldType != typeof(InteractionBubbleGUI)))
                {
                    return false;
                }

                try
                {
                    object value = PrefabField.GetValue(null);
                    if (value is GameObject gameObject && gameObject != null)
                    {
                        prefabObject = gameObject;
                        return true;
                    }
                    if (value is InteractionBubbleGUI bubble &&
                        bubble != null && bubble.gameObject != null)
                    {
                        prefabObject = bubble.gameObject;
                        return true;
                    }
                }
                catch
                {
                    // A missing or unreadable native binding is not evidence
                    // that a candidate can safely be mutated or destroyed.
                }
                return false;
            }

            internal static bool TryReadAvailable(out bool available)
            {
                available = false;
                if (AvailableField == null ||
                    AvailableField.FieldType != typeof(bool))
                {
                    return false;
                }

                try
                {
                    object value = AvailableField.GetValue(null);
                    if (!(value is bool))
                        return false;
                    available = (bool)value;
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            internal static bool TryGetProgressWidgetPrefab(
                WidgetsBubbleGUI container,
                out BubbleWidgetBase prefab)
            {
                prefab = null;
                if (container == null || container.gameObject == null ||
                    WidgetPrefabsField == null ||
                    WidgetPrefabsField.FieldType !=
                        typeof(Dictionary<Type, BubbleWidgetBase>))
                {
                    return false;
                }

                try
                {
                    var prefabs = WidgetPrefabsField.GetValue(null) as
                        Dictionary<Type, BubbleWidgetBase>;
                    if (prefabs == null ||
                        !prefabs.TryGetValue(typeof(BubbleWidgetProgressData),
                            out prefab) ||
                        prefab == null || prefab.gameObject == null ||
                        !IsInSubtree(prefab.transform, container.transform))
                    {
                        prefab = null;
                        return false;
                    }

                    return true;
                }
                catch
                {
                    prefab = null;
                    return false;
                }
            }

            internal static bool IsSharedBubbleObject(
                GameObject candidate,
                InteractionBubbleGUI capturedTemplate,
                GameObject capturedNativePrefab)
            {
                if (candidate == null || BubblesField == null ||
                    BubblesField.FieldType !=
                        typeof(Dictionary<long, InteractionBubbleGUI>) ||
                    !TryReadNativePrefabObject(out GameObject currentNativePrefab))
                {
                    return true;
                }

                try
                {
                    if ((capturedNativePrefab != null &&
                         ReferenceEquals(candidate, capturedNativePrefab)) ||
                        ReferenceEquals(candidate, currentNativePrefab))
                    {
                        return true;
                    }

                    if (capturedTemplate != null &&
                        ReferenceEquals(candidate, capturedTemplate.gameObject))
                    {
                        return true;
                    }

                    GUIElements gui = GUIElements.me;
                    if (gui?.interaction_bubble != null &&
                        ReferenceEquals(candidate,
                            gui.interaction_bubble.gameObject))
                    {
                        return true;
                    }

                    var bubbles = BubblesField.GetValue(null) as
                        Dictionary<long, InteractionBubbleGUI>;
                    if (bubbles == null)
                        return true;
                    foreach (InteractionBubbleGUI bubble in bubbles.Values)
                    {
                        if (bubble != null &&
                            ReferenceEquals(candidate, bubble.gameObject))
                        {
                            return true;
                        }
                    }
                    return false;
                }
                catch
                {
                    return true;
                }
            }

            internal static bool IsReady(
                InteractionBubbleGUI bubble,
                bool requireInactive,
                bool requireSimpleTable,
                BubbleWidgetBase expectedProgressPrefab)
            {
                if (bubble == null || bubble.gameObject == null ||
                    InitializedField == null || TransformField == null ||
                    PointsField == null || CornersField == null ||
                    UiTableField == null || SimpleTableField == null ||
                    WidgetField == null || WidgetPrefabsField == null)
                {
                    return false;
                }

                try
                {
                    Transform root = bubble.transform;
                    if (!(InitializedField.GetValue(bubble) is bool initialized) ||
                        !initialized ||
                        !ReferenceEquals(TransformField.GetValue(bubble), root))
                    {
                        return false;
                    }

                    var points = PointsField.GetValue(bubble) as
                        IList<BubbleCornerPoint>;
                    var corners = CornersField.GetValue(bubble) as GameObject[];
                    if (points == null || points.Count < 4 ||
                        corners == null || corners.Length < 4 ||
                        !IsInSubtree(points[0]?.transform, root) ||
                        !IsInSubtree(points[3]?.transform, root) ||
                        !IsInSubtree(corners[0]?.transform, root) ||
                        !IsInSubtree(corners[3]?.transform, root))
                    {
                        return false;
                    }

                    var simpleTable = SimpleTableField.GetValue(bubble) as
                        SimpleUITable;
                    var uiTable = UiTableField.GetValue(bubble) as UITable;
                    UIWidget widget = WidgetField.GetValue(bubble) as UIWidget;
                    if (widget == null || !IsInSubtree(widget.transform, root) ||
                        (requireSimpleTable && simpleTable == null) ||
                        (simpleTable == null && uiTable == null))
                    {
                        return false;
                    }

                    if (simpleTable != null &&
                        !IsInSubtree(simpleTable.transform, root))
                    {
                        return false;
                    }
                    if (uiTable != null && !IsInSubtree(uiTable.transform, root))
                        return false;

                    if (requireInactive &&
                        (bubble.gameObject.activeSelf ||
                         bubble.gameObject.activeInHierarchy))
                    {
                        return false;
                    }

                    if (expectedProgressPrefab != null)
                    {
                        if (!TryGetProgressWidgetPrefab(
                                GUIElements.me?.bubble_widgets_container,
                                out BubbleWidgetBase currentPrefab) ||
                            !ReferenceEquals(expectedProgressPrefab,
                                currentPrefab))
                        {
                            return false;
                        }
                    }

                    return true;
                }
                catch
                {
                    return false;
                }
            }

            private static bool IsInSubtree(Transform candidate, Transform root)
            {
                return candidate != null && root != null &&
                    (ReferenceEquals(candidate, root) || candidate.IsChildOf(root));
            }
        }

        private void ClearAllRemoteStates(PeerRecordReleaseReason reason)
        {
            acceptedRemoteIndicatorTickets.Clear();
            RemoteViews.ReleaseAll(reason);
        }

        private void ReleaseRemoteIndicatorRecord(
            PeerSessionKey key,
            RemoteIndicatorView view,
            PeerRecordReleaseReason reason)
        {
            if (view == null)
                return;

            view.Retired = true;
            if (view.ReceiveTicket != null &&
                acceptedRemoteIndicatorTickets.TryGetValue(
                    key.SteamId,
                    out RemoteIndicatorReceiveTicket currentTicket) &&
                ReferenceEquals(currentTicket, view.ReceiveTicket))
            {
                acceptedRemoteIndicatorTickets.Remove(key.SteamId);
            }
            view.State = null;
            view.Binding = null;
            QueueRemoteBubbleDisposal(view, view.Bubble);
            view.Bubble = null;
            view.BubbleClaim = null;
            view.BubbleStage = RemoteBubbleStage.None;
        }

        private void UpdateRemoteIndicators(float now)
        {
            RemoteViews.ReleaseExpired(now);
            RemoteViews.ReleaseStale(IsRemoteIndicatorBindingCurrentForSweep,
                PeerRecordReleaseReason.SceneTransition);

            IReadOnlyList<PeerSessionRecordEntry<RemoteIndicatorView>> snapshot =
                RemoteViews.SnapshotOrdered();
            for (int i = 0; i < snapshot.Count; i++)
            {
                PeerSessionRecordEntry<RemoteIndicatorView> entry = snapshot[i];
                if (!RemoteViews.TryGet(entry.Key, out RemoteIndicatorView held) ||
                    !ReferenceEquals(held, entry.Record) ||
                    held.Retired || held.State == null || held.Binding == null)
                {
                    continue;
                }

                IndicatorState state = held.State;
                RemoteIndicatorBinding binding = held.Binding;
                RemoteIndicatorReceiveTicket ticket = held.ReceiveTicket;
                if (!IsViewBindingCurrent(held, state, binding, ticket))
                {
                    if (IsRemoteIndicatorRecordCurrent(
                            entry.Key, held, state, binding, ticket))
                    {
                        RemoteViews.Release(entry.Key,
                            PeerRecordReleaseReason.SceneTransition);
                    }
                    continue;
                }

                if (state.Active)
                    EnsureRemoteBubble(held);
            }
        }

        private bool IsViewBindingCurrent(RemoteIndicatorView view)
        {
            return view != null && IsViewBindingCurrent(
                view, view.State, view.Binding, view.ReceiveTicket);
        }

        private bool IsViewBindingCurrent(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            RemoteIndicatorReceiveTicket ticket)
        {
            if (!IsRemoteIndicatorRecordCurrent(
                    ticket == null ? default(PeerSessionKey) : ticket.Key,
                    view, state, binding, ticket))
            {
                return false;
            }

            bool bindingCurrent = IsBindingCurrent(binding);
            return bindingCurrent && IsRemoteIndicatorRecordCurrent(
                ticket.Key, view, state, binding, ticket);
        }

        private bool IsRemoteIndicatorBindingCurrentForSweep(
            PeerSessionKey key)
        {
            if (!RemoteViews.TryGet(key, out RemoteIndicatorView view) ||
                view == null)
            {
                return false;
            }

            IndicatorState state = view.State;
            RemoteIndicatorBinding binding = view.Binding;
            RemoteIndicatorReceiveTicket ticket = view.ReceiveTicket;
            if (!IsRemoteIndicatorRecordCurrent(
                    key, view, state, binding, ticket))
            {
                // Another accepted frame replaced the snapshot while the sweep
                // was preparing. Keep this key until the next owner tick.
                return true;
            }

            bool bindingCurrent = IsBindingCurrent(binding);
            return !IsRemoteIndicatorRecordCurrent(
                key, view, state, binding, ticket) || bindingCurrent;
        }

        private bool IsBindingCurrent(RemoteIndicatorBinding binding)
        {
            if (binding == null || binding.Actor == CSteamID.Nil ||
                !IsSyncEnabled || !IsOnline || !isActiveAndEnabled ||
                !IsStateReceiverReady ||
                binding.ReceiverSubscriptionCycle == null ||
                !ReferenceEquals(binding.ReceiverSubscriptionCycle,
                    StateReceiverSubscriptionCycle) ||
                binding.Key.SteamId != binding.Actor.m_SteamID ||
                !binding.Key.IsValid || binding.ActorContext == null ||
                binding.ActorHandle == null || binding.LocalActorContext == null ||
                binding.LocalActorHandle == null || binding.Transport == null ||
                binding.Lobby == null || binding.Online == null ||
                binding.Avatar == null || binding.Game == null ||
                binding.GuiElements == null || binding.Template == null ||
                binding.NativePrefabObject == null ||
                binding.BubbleParent == null || binding.GuiCamera == null ||
                binding.WorldCamera == null)
            {
                return false;
            }

            if (!binding.ActorContext.TryResume(
                    out SteamIdCharacterHandle currentActor, out _) ||
                !ReferenceEquals(currentActor, binding.ActorHandle) ||
                currentActor.SteamId != binding.Actor.m_SteamID ||
                !binding.LocalActorContext.TryResume(
                    out SteamIdCharacterHandle currentLocalActor, out _) ||
                !ReferenceEquals(currentLocalActor, binding.LocalActorHandle) ||
                currentLocalActor.SteamId == binding.Actor.m_SteamID)
            {
                return false;
            }

            SteamP2PManager currentTransport = SteamP2PManager.Instance;
            if (!ReferenceEquals(currentTransport, binding.Transport) ||
                !binding.Transport.TryGetActiveWorldGenerationNamespace(
                    out object currentNamespace, out ulong currentGeneration) ||
                !ReferenceEquals(currentNamespace, binding.WorldNamespace) ||
                currentGeneration != binding.WorldGeneration)
            {
                return false;
            }

            SteamLobbyManager currentLobby = SteamLobbyManager.Instance;
            if (!ReferenceEquals(currentLobby, binding.Lobby) ||
                currentLobby.CurrentLobbyID != binding.LobbyId ||
                binding.LobbyId == CSteamID.Nil)
            {
                return false;
            }

            MainGame game = MainGame.me;
            if (!MainGame.game_started || !ReferenceEquals(game, binding.Game) ||
                !ReferenceEquals(game.save, binding.SaveIdentity) ||
                !ReferenceEquals(game.save_slot, binding.SaveSlotIdentity) ||
                !ReferenceEquals(game.world_root, binding.WorldRoot) ||
                !ReferenceEquals(game.player, binding.LocalPlayer?.wgo) ||
                !ReferenceEquals(game.player_char, binding.LocalCharacter) ||
                !ReferenceEquals(game.gui_cam, binding.GuiCamera) ||
                !ReferenceEquals(game.world_cam, binding.WorldCamera) ||
                !ReferenceEquals(game.gui_elements, binding.GuiElements) ||
                !ReferenceEquals(WGORegistry.Instance, binding.Registry) ||
                !ReferenceEquals(GUIElements.me, binding.GuiElements) ||
                !ReferenceEquals(binding.GuiElements.bubble_widgets_container,
                    binding.BubbleWidgetsContainer) ||
                !ReferenceEquals(binding.GuiElements.interaction_bubble,
                    binding.Template) ||
                !RemoteBubbleNativeBindings.TryReadNativePrefabObject(
                    out GameObject currentNativePrefab) ||
                !ReferenceEquals(currentNativePrefab,
                    binding.NativePrefabObject) ||
                !ReferenceEquals(binding.Template.transform.parent,
                    binding.BubbleParent) ||
                binding.Template.gameObject == null ||
                binding.Template.gameObject.activeSelf ||
                !RemoteBubbleNativeBindings.TryGetProgressWidgetPrefab(
                    binding.BubbleWidgetsContainer,
                    out BubbleWidgetBase progressPrefab) ||
                !ReferenceEquals(progressPrefab, binding.ProgressWidgetPrefab))
            {
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (!ReferenceEquals(online, binding.Online) ||
                !online.IsOnlineCoopEnabled ||
                !online.TryCaptureRemotePresentationTarget(
                    binding.Actor, out RemotePlayerPresentationTarget avatar) ||
                !SameAvatar(binding.Avatar, avatar) ||
                avatar.Key != binding.Key ||
                !ReferenceEquals(avatar.WorldObject.bubble_pos_tf,
                    binding.ActorAnchor) ||
                ReferenceEquals(binding.ActorAnchor, game.player?.bubble_pos_tf) ||
                (!ReferenceEquals(binding.ActorAnchor,
                    avatar.WorldObject.transform) &&
                 !binding.ActorAnchor.IsChildOf(avatar.WorldObject.transform)) ||
                !ReferenceEquals(binding.ActorHandle, currentActor))
            {
                return false;
            }

            if (binding.WorkTarget == null)
            {
                if (binding.WorkTargetTransform != null ||
                    binding.WorkTargetComponents != null ||
                    binding.WorkTargetHp != null || binding.WorkTargetCraft != null)
                {
                    return false;
                }
            }
            else if (binding.WorkTarget.is_removed ||
                binding.WorkTarget.unique_id != binding.TargetUniqueId ||
                binding.WorkTarget.obj_id != binding.TargetObjId ||
                binding.WorkTarget.custom_tag != binding.TargetCustomTag ||
                !binding.Registry.IsCurrentRegistration(
                    binding.WorkTarget, binding.TargetUniqueId) ||
                !ReferenceEquals(binding.WorkTarget.transform,
                    binding.WorkTargetTransform) ||
                !ReferenceEquals(binding.WorkTarget.components,
                    binding.WorkTargetComponents) ||
                !ReferenceEquals(binding.WorkTarget.components?.hp,
                    binding.WorkTargetHp) ||
                !ReferenceEquals(binding.WorkTarget.components?.craft,
                    binding.WorkTargetCraft) ||
                !ReferenceEquals(binding.WorkTarget.obj_def,
                    binding.WorkTargetDefinition) ||
                !ReferenceEquals(binding.WorkTargetCraft?.current_craft,
                    binding.WorkTargetCurrentCraft) ||
                (binding.WorkTargetCraft?.current_craft?.id ?? string.Empty) !=
                    binding.WorkTargetCurrentCraftId ||
                (binding.WorkTargetCraft?.is_crafting ?? false) !=
                    binding.WorkTargetIsCrafting)
            {
                return false;
            }

            return RemoteBubbleNativeBindings.IsReady(
                binding.Template,
                requireInactive: true,
                requireSimpleTable: true,
                binding.ProgressWidgetPrefab) &&
                RemoteBubbleNativeBindings.TryReadAvailable(out _) &&
                IsCapturedBindingPinsCurrent(binding, avatar);
        }

        // TryCaptureRemotePresentationTarget validates the admitted avatar and
        // may reenter application code. Recheck every captured, mutable native
        // environment pin after it returns so that a callback which replaces a
        // save, GUI root, local actor, or target cannot leave the old binding
        // looking current merely because the avatar itself stayed the same.
        private bool IsCapturedBindingPinsCurrent(
            RemoteIndicatorBinding binding,
            RemotePlayerPresentationTarget avatar)
        {
            if (binding == null || avatar == null || !IsSyncEnabled ||
                !IsOnline || !isActiveAndEnabled || !IsStateReceiverReady ||
                !ReferenceEquals(binding.ReceiverSubscriptionCycle,
                    StateReceiverSubscriptionCycle) ||
                binding.Key.SteamId != binding.Actor.m_SteamID ||
                !binding.Key.IsValid)
            {
                return false;
            }

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!ReferenceEquals(transport, binding.Transport) ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out object currentNamespace, out ulong currentGeneration) ||
                !ReferenceEquals(currentNamespace, binding.WorldNamespace) ||
                currentGeneration != binding.WorldGeneration)
            {
                return false;
            }

            // Registry resume is a locked identity lookup. Perform it after the
            // world-root proof query so these actor checks are the final custody
            // revalidation after any external native continuation.
            if (!binding.ActorContext.TryResume(
                    out SteamIdCharacterHandle actor, out _) ||
                !ReferenceEquals(actor, binding.ActorHandle) ||
                !binding.LocalActorContext.TryResume(
                    out SteamIdCharacterHandle localActor, out _) ||
                !ReferenceEquals(localActor, binding.LocalActorHandle) ||
                localActor.SteamId == binding.Actor.m_SteamID)
            {
                return false;
            }

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            MainGame game = MainGame.me;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (!ReferenceEquals(lobby, binding.Lobby) ||
                lobby.CurrentLobbyID != binding.LobbyId ||
                binding.LobbyId == CSteamID.Nil ||
                !MainGame.game_started || !ReferenceEquals(game, binding.Game) ||
                !ReferenceEquals(game.save, binding.SaveIdentity) ||
                !ReferenceEquals(game.save_slot, binding.SaveSlotIdentity) ||
                !ReferenceEquals(game.world_root, binding.WorldRoot) ||
                !ReferenceEquals(game.player, binding.LocalPlayer?.wgo) ||
                !ReferenceEquals(game.player_char, binding.LocalCharacter) ||
                !ReferenceEquals(game.gui_cam, binding.GuiCamera) ||
                !ReferenceEquals(game.world_cam, binding.WorldCamera) ||
                !ReferenceEquals(game.gui_elements, binding.GuiElements) ||
                !ReferenceEquals(WGORegistry.Instance, binding.Registry) ||
                !ReferenceEquals(GUIElements.me, binding.GuiElements) ||
                !ReferenceEquals(binding.GuiElements.bubble_widgets_container,
                    binding.BubbleWidgetsContainer) ||
                !ReferenceEquals(binding.GuiElements.interaction_bubble,
                    binding.Template) ||
                !RemoteBubbleNativeBindings.TryReadNativePrefabObject(
                    out GameObject currentNativePrefab) ||
                !ReferenceEquals(currentNativePrefab,
                    binding.NativePrefabObject) ||
                !ReferenceEquals(binding.Template.transform.parent,
                    binding.BubbleParent) ||
                binding.Template.gameObject == null ||
                binding.Template.gameObject.activeSelf ||
                !ReferenceEquals(online, binding.Online) ||
                !online.IsOnlineCoopEnabled ||
                !ReferenceEquals(avatar.ManagerIdentity, online) ||
                avatar.Actor != binding.Actor || avatar.Key != binding.Key ||
                !ReferenceEquals(avatar.Player, binding.Avatar.Player) ||
                !ReferenceEquals(avatar.WorldObject,
                    binding.Avatar.WorldObject) ||
                !ReferenceEquals(avatar.ComponentsIdentity,
                    binding.Avatar.ComponentsIdentity) ||
                !ReferenceEquals(avatar.Character, binding.Avatar.Character) ||
                !ReferenceEquals(avatar.ToolIdentity,
                    binding.Avatar.ToolIdentity) ||
                !ReferenceEquals(avatar.AttackIdentity,
                    binding.Avatar.AttackIdentity) ||
                !ReferenceEquals(avatar.RecordIdentity,
                    binding.Avatar.RecordIdentity) ||
                !ReferenceEquals(binding.Avatar.Player?.wgo,
                    binding.Avatar.WorldObject) ||
                !ReferenceEquals(binding.Avatar.WorldObject?.components,
                    binding.Avatar.ComponentsIdentity) ||
                !ReferenceEquals(binding.Avatar.WorldObject?.components?.character,
                    binding.Avatar.Character) ||
                !ReferenceEquals(binding.Avatar.WorldObject?.components?.tool,
                    binding.Avatar.ToolIdentity) ||
                !ReferenceEquals(binding.Avatar.Character?.attack,
                    binding.Avatar.AttackIdentity) ||
                !ReferenceEquals(binding.Avatar.Character?.wgo,
                    binding.Avatar.WorldObject) ||
                !ReferenceEquals(binding.Avatar.WorldObject.bubble_pos_tf,
                    binding.ActorAnchor) ||
                ReferenceEquals(binding.ActorAnchor,
                    game.player?.bubble_pos_tf) ||
                (!ReferenceEquals(binding.ActorAnchor,
                    binding.Avatar.WorldObject.transform) &&
                 !binding.ActorAnchor.IsChildOf(
                    binding.Avatar.WorldObject.transform)))
            {
                return false;
            }

            if (binding.WorkTarget != null &&
                (binding.WorkTarget.is_removed ||
                 binding.WorkTarget.unique_id != binding.TargetUniqueId ||
                 binding.WorkTarget.obj_id != binding.TargetObjId ||
                 binding.WorkTarget.custom_tag != binding.TargetCustomTag ||
                 !binding.Registry.IsCurrentRegistration(
                    binding.WorkTarget, binding.TargetUniqueId) ||
                 !ReferenceEquals(binding.WorkTarget.transform,
                    binding.WorkTargetTransform) ||
                 !ReferenceEquals(binding.WorkTarget.components,
                    binding.WorkTargetComponents) ||
                 !ReferenceEquals(binding.WorkTarget.components?.hp,
                    binding.WorkTargetHp) ||
                 !ReferenceEquals(binding.WorkTarget.components?.craft,
                    binding.WorkTargetCraft) ||
                 !ReferenceEquals(binding.WorkTarget.obj_def,
                    binding.WorkTargetDefinition) ||
                 !ReferenceEquals(binding.WorkTargetCraft?.current_craft,
                    binding.WorkTargetCurrentCraft) ||
                 (binding.WorkTargetCraft?.current_craft?.id ?? string.Empty) !=
                    binding.WorkTargetCurrentCraftId ||
                 (binding.WorkTargetCraft?.is_crafting ?? false) !=
                    binding.WorkTargetIsCrafting))
            {
                return false;
            }

            return RemoteBubbleNativeBindings.IsReady(
                    binding.Template, requireInactive: true,
                    requireSimpleTable: true, binding.ProgressWidgetPrefab) &&
                RemoteBubbleNativeBindings.TryGetProgressWidgetPrefab(
                    binding.BubbleWidgetsContainer,
                    out BubbleWidgetBase progressPrefab) &&
                ReferenceEquals(progressPrefab, binding.ProgressWidgetPrefab) &&
                RemoteBubbleNativeBindings.TryReadAvailable(out _);
        }

        private bool IsBindingCurrent(
            RemoteIndicatorBinding binding,
            object sequenceOperation)
        {
            return sequenceOperation != null &&
                IsSyncSequenceOperationCurrent(sequenceOperation) &&
                IsBindingCurrent(binding) &&
                IsSyncSequenceOperationCurrent(sequenceOperation);
        }

        private static bool SameAvatar(
            RemotePlayerPresentationTarget left,
            RemotePlayerPresentationTarget right)
        {
            return left != null && right != null &&
                ReferenceEquals(left.ManagerIdentity, right.ManagerIdentity) &&
                ReferenceEquals(left.RecordIdentity, right.RecordIdentity) &&
                left.Actor == right.Actor && left.Key == right.Key &&
                ReferenceEquals(left.Player, right.Player) &&
                ReferenceEquals(left.WorldObject, right.WorldObject) &&
                ReferenceEquals(left.ComponentsIdentity, right.ComponentsIdentity) &&
                ReferenceEquals(left.Character, right.Character) &&
                ReferenceEquals(left.ToolIdentity, right.ToolIdentity) &&
                ReferenceEquals(left.AttackIdentity, right.AttackIdentity);
        }

        private void EnsureRemoteBubble(RemoteIndicatorView view)
        {
            if (WorkIndicatorRemoteBubbleDisposalPump.IsNativeCallActive ||
                WorkIndicatorRemoteBubbleDisposalPump.HasPendingDisposals ||
                view == null || view.CreatingBubble)
            {
                return;
            }

            IndicatorState state = view.State;
            RemoteIndicatorBinding binding = view.Binding;
            RemoteIndicatorReceiveTicket ticket = view.ReceiveTicket;
            if (!IsViewBindingCurrent(view, state, binding, ticket) ||
                state.Kind == IndicatorKind.None)
                return;

            // CraftSync applies the real CraftComponent progress on every peer,
            // so crafting keeps its vanilla bubble and never gains a duplicate.
            if (state.Kind == IndicatorKind.CraftingProgress)
            {
                if (IsRemoteIndicatorRecordCurrent(
                        ticket.Key, view, state, binding, ticket))
                {
                    RetireRemoteBubble(view);
                }
                return;
            }

            if (state.Kind != IndicatorKind.HpProgress)
                return;

            if (ReferenceEquals(view.Bubble, null) || view.Bubble == null ||
                view.Bubble.gameObject == null)
            {
                // Unity's overloaded null hides destroyed wrappers. Release
                // the exact capacity receipt even when DestroyAll has already
                // destroyed its GameObject; otherwise a full roster can never
                // claim a replacement and will retry by copying more clones.
                if (view.BubbleClaim != null &&
                    ReferenceEquals(view.BubbleClaim.Bubble, view.Bubble))
                {
                    WorkIndicatorRemoteBubbleDisposalPump.ReleaseAndQueue(
                        view.BubbleClaim);
                }
                view.Bubble = null;
                view.BubbleClaim = null;
                view.BubbleStage = RemoteBubbleStage.None;
            }

            if (view.Bubble != null &&
                !RemoteBubbleNativeBindings.IsReady(
                    view.Bubble,
                    requireInactive: false,
                    requireSimpleTable: true,
                    binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, view.Bubble,
                    view.BubbleClaim);
                return;
            }

            if (!RemoteBubbleNativeBindings.TryReadAvailable(out bool available))
            {
                ReleaseViewIfCurrent(view, state, binding, ticket,
                    PeerRecordReleaseReason.SceneTransition);
                return;
            }

            if (view.Bubble == null)
            {
                if (!available)
                    return;
                CreateRemoteBubble(view, binding, ticket);
                if (view.Bubble == null)
                    return;
            }

            InteractionBubbleGUI bubble = view.Bubble;
            if (!ReferenceEquals(view.Binding, binding) ||
                !ReferenceEquals(view.Bubble, bubble) || bubble == null)
            {
                return;
            }
            if (!IsViewBindingCurrent(view, state, binding, ticket) ||
                !IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, state, binding, ticket))
            {
                return;
            }
            if (!RemoteBubbleNativeBindings.IsReady(
                    bubble, false, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, bubble, view.BubbleClaim);
                return;
            }

            if (view.BubbleStage < RemoteBubbleStage.Shown)
            {
                if (!RemoteBubbleNativeBindings.TryReadAvailable(out available))
                {
                    ReleaseViewIfCurrent(view, state, binding, ticket,
                        PeerRecordReleaseReason.SceneTransition);
                    return;
                }
                if (!available)
                    return;
                ShowRemoteBubble(view, state, binding, bubble, ticket);
                if (view.BubbleStage < RemoteBubbleStage.Shown)
                    return;
            }

            if (view.BubbleStage < RemoteBubbleStage.Linked)
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, view.BubbleClaim) ||
                    !RemoteBubbleNativeBindings.TryReadAvailable(out available))
                {
                    if (view.BubbleStage >= RemoteBubbleStage.Shown)
                        ReleaseViewIfCurrent(view, state, binding, ticket,
                            PeerRecordReleaseReason.SceneTransition);
                    return;
                }
                if (!available)
                    return;
                LinkRemoteBubble(view, state, binding, bubble, ticket);
                if (view.BubbleStage < RemoteBubbleStage.Linked)
                    return;
            }

            if (view.BubbleStage < RemoteBubbleStage.Aligned)
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, view.BubbleClaim) ||
                    !RemoteBubbleNativeBindings.TryReadAvailable(out available))
                {
                    if (view.BubbleStage >= RemoteBubbleStage.Linked)
                        ReleaseViewIfCurrent(view, state, binding, ticket,
                            PeerRecordReleaseReason.SceneTransition);
                    return;
                }
                if (!available)
                    return;
                AlignRemoteBubble(view, state, binding, bubble, ticket);
                if (view.BubbleStage < RemoteBubbleStage.Aligned)
                    return;
            }

            if (!IsExactBubbleCurrent(
                    view, state, binding, bubble, ticket, view.BubbleClaim) ||
                !RemoteBubbleNativeBindings.TryReadAvailable(out available))
            {
                ReleaseViewIfCurrent(view, state, binding, ticket,
                    PeerRecordReleaseReason.SceneTransition);
                return;
            }
            bool shouldBeActive = available;
            if (bubble.gameObject.activeSelf != shouldBeActive)
                SetRemoteBubbleActive(
                    view, state, binding, bubble, ticket, shouldBeActive);
        }

        private void CreateRemoteBubble(
            RemoteIndicatorView view,
            RemoteIndicatorBinding binding,
            RemoteIndicatorReceiveTicket ticket)
        {
            if (!IsViewBindingCurrent(view, view.State, binding, ticket) ||
                view.Bubble != null ||
                !RemoteBubbleNativeBindings.IsReady(
                    binding.Template, true, true, binding.ProgressWidgetPrefab))
            {
                return;
            }

            // Ensure cleanup custody exists before making a native clone; pump
            // creation itself can invoke Unity callbacks.
            WorkIndicatorRemoteBubbleDisposalPump.Ensure();
            if (!IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, view.State, binding, ticket) ||
                !IsBindingCurrent(binding) ||
                !IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, view.State, binding, ticket))
            {
                return;
            }

            InteractionBubbleGUI clone = null;
            view.CreatingBubble = true;
            BeginRemoteBubbleNativeCall();
            try
            {
                clone = binding.Template.Copy(
                    binding.BubbleParent,
                    false,
                    $"Remote Work Indicator {binding.Actor.m_SteamID}");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not copy a remote indicator bubble: {ex.Message}");
            }
            finally
            {
                EndRemoteBubbleNativeCall();
                view.CreatingBubble = false;
            }

            if (clone == null || clone.gameObject == null)
                return;

            if (!WorkIndicatorRemoteBubbleDisposalPump.TryClaim(
                    clone.gameObject, clone, binding.Template,
                    binding.NativePrefabObject,
                    out WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim))
            {
                // Copy is expected to instantiate, but alias/adoption behavior
                // is not assumed. Never alter a rejected/shared object.
                return;
            }

            view.Bubble = clone;
            view.BubbleClaim = claim;
            view.BubbleStage = RemoteBubbleStage.Copied;

            bool bindingCurrent = IsBindingCurrent(binding);
            if (!bindingCurrent || view.State == null ||
                !IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, view.State, binding, ticket) ||
                clone.gameObject.activeSelf ||
                !ReferenceEquals(clone.transform.parent, binding.BubbleParent) ||
                RemoteBubbleNativeBindings.IsSharedBubbleObject(
                    clone.gameObject, binding.Template,
                    binding.NativePrefabObject) ||
                !RemoteBubbleNativeBindings.IsReady(
                    clone, true, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, clone, claim);
                return;
            }
        }

        private void ShowRemoteBubble(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble,
            RemoteIndicatorReceiveTicket ticket)
        {
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                view?.BubbleClaim;
            if (!IsExactBubbleCurrent(view, state, binding, bubble, ticket, claim) ||
                !RemoteBubbleNativeBindings.TryReadAvailable(out bool available) ||
                !available)
            {
                return;
            }

            WorldGameObject context = binding.BubbleContext;
            if (context == null)
                return;

            var data = new BubbleWidgetDataContainer(context);
            var progress = new BubbleWidgetProgressData(
                () => GetRemoteProgress(view, binding, bubble), 0, 2)
            {
                widget_id = BubbleWidgetData.WidgetID.HPProgress
            };
            data.AddData(progress);

            BeginRemoteBubbleNativeCall();
            try
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, claim))
                    return;
                bubble.Show(data, true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not show a remote indicator bubble: {ex.Message}");
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }
            finally
            {
                EndRemoteBubbleNativeCall();
            }

            if (!IsOwnedBubbleCurrent(view, bubble, claim) ||
                !RemoteBubbleNativeBindings.IsReady(
                    bubble, false, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }

            view.BubbleStage = RemoteBubbleStage.Shown;
        }

        private void LinkRemoteBubble(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble,
            RemoteIndicatorReceiveTicket ticket)
        {
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                view?.BubbleClaim;
            if (!IsExactBubbleCurrent(view, state, binding, bubble, ticket, claim) ||
                binding.ActorAnchor == null)
            {
                return;
            }

            BeginRemoteBubbleNativeCall();
            try
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, claim))
                    return;
                bubble.LinkTransform(binding.ActorAnchor);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not link a remote indicator bubble: {ex.Message}");
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }
            finally
            {
                EndRemoteBubbleNativeCall();
            }

            if (!IsOwnedBubbleCurrent(view, bubble, claim) ||
                !RemoteBubbleNativeBindings.IsReady(
                    bubble, false, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }

            view.BubbleStage = RemoteBubbleStage.Linked;
        }

        private void AlignRemoteBubble(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble,
            RemoteIndicatorReceiveTicket ticket)
        {
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                view?.BubbleClaim;
            WorldGameObject context = binding.BubbleContext;
            if (!IsExactBubbleCurrent(
                    view, state, binding, bubble, ticket, claim) || context == null)
                return;

            BeginRemoteBubbleNativeCall();
            try
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, claim))
                    return;
                bubble.RefreshAlign(context);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not align a remote indicator bubble: {ex.Message}");
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }
            finally
            {
                EndRemoteBubbleNativeCall();
            }

            if (!IsOwnedBubbleCurrent(view, bubble, claim) ||
                !RemoteBubbleNativeBindings.IsReady(
                    bubble, false, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }

            view.BubbleStage = RemoteBubbleStage.Aligned;
        }

        private void SetRemoteBubbleActive(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble,
            RemoteIndicatorReceiveTicket ticket,
            bool active)
        {
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                view?.BubbleClaim;
            if (!IsExactBubbleCurrent(view, state, binding, bubble, ticket, claim) ||
                bubble.gameObject.activeSelf == active)
            {
                return;
            }

            BeginRemoteBubbleNativeCall();
            try
            {
                if (!IsExactBubbleCurrent(
                        view, state, binding, bubble, ticket, claim))
                    return;
                bubble.gameObject.SetActive(active);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not change remote indicator visibility: {ex.Message}");
                RetireRemoteBubbleIfOwned(view, bubble, claim);
                return;
            }
            finally
            {
                EndRemoteBubbleNativeCall();
            }

            if (!IsOwnedBubbleCurrent(view, bubble, claim) ||
                !RemoteBubbleNativeBindings.IsReady(
                    bubble, false, true, binding.ProgressWidgetPrefab))
            {
                RetireRemoteBubbleIfOwned(view, bubble, claim);
            }
        }

        private bool IsExactBubbleCurrent(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble,
            RemoteIndicatorReceiveTicket ticket,
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim)
        {
            if (!IsBubbleClaimedBy(view, bubble, claim) || state == null ||
                !state.Active ||
                !IsRemoteIndicatorRecordCurrent(
                    ticket == null ? default(PeerSessionKey) : ticket.Key,
                    view, state, binding, ticket))
            {
                return false;
            }

            bool current = IsBindingCurrent(binding);
            return current && IsBubbleClaimedBy(view, bubble, claim) &&
                IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, state, binding, ticket);
        }

        private bool IsOwnedBubbleCurrent(
            RemoteIndicatorView view,
            InteractionBubbleGUI bubble,
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim)
        {
            if (!IsBubbleClaimedBy(view, bubble, claim))
                return false;

            IndicatorState state = view.State;
            RemoteIndicatorBinding binding = view.Binding;
            RemoteIndicatorReceiveTicket ticket = view.ReceiveTicket;
            if (!IsRemoteIndicatorRecordCurrent(
                    ticket == null ? default(PeerSessionKey) : ticket.Key,
                    view, state, binding, ticket))
            {
                return false;
            }

            bool current = IsBindingCurrent(binding);
            return current && IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, state, binding, ticket) &&
                IsBubbleClaimedBy(view, bubble, claim);
        }

        private static bool IsBubbleClaimedBy(
            RemoteIndicatorView view,
            InteractionBubbleGUI bubble,
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim)
        {
            return view != null && !view.Retired && view.State != null &&
                view.State.Active && bubble != null && bubble.gameObject != null &&
                claim != null && claim.Active &&
                ReferenceEquals(view.Bubble, bubble) &&
                ReferenceEquals(view.BubbleClaim, claim) &&
                ReferenceEquals(claim.Bubble, bubble) &&
                ReferenceEquals(claim.GameObject, bubble.gameObject) &&
                !IsSharedRemoteBubbleObject(
                    claim.GameObject, claim.CapturedTemplate,
                    claim.CapturedNativePrefab);
        }

        private float GetRemoteProgress(
            RemoteIndicatorView view,
            RemoteIndicatorBinding binding,
            InteractionBubbleGUI bubble)
        {
            if (view == null)
                return -1f;

            WorkIndicatorRemoteBubbleDisposalPump.BeginProgressGetter();
            try
            {
                IndicatorState state = view.State;
                RemoteIndicatorReceiveTicket ticket = view.ReceiveTicket;
                WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                    view.BubbleClaim;
                if (binding == null || !IsBubbleClaimedBy(view, bubble, claim) ||
                    !IsRemoteIndicatorRecordCurrent(
                        ticket == null ? default(PeerSessionKey) : ticket.Key,
                        view, state, binding, ticket))
                {
                    return -1f;
                }

                bool current = IsBindingCurrent(binding);
                if (!current ||
                    !IsRemoteIndicatorRecordCurrent(
                        ticket.Key, view, state, binding, ticket) ||
                    !IsBubbleClaimedBy(view, bubble, claim))
                {
                    return -1f;
                }

                return Mathf.Clamp01(state.Progress);
            }
            catch
            {
                return -1f;
            }
            finally
            {
                // This only releases the read-only guard. Physical cleanup is
                // exclusively drained by the later persistent pump tick.
                WorkIndicatorRemoteBubbleDisposalPump.EndProgressGetter();
            }
        }

        private bool IsReadOnlyBindingCurrent(RemoteIndicatorBinding binding)
        {
            // The native getter intentionally performs no cleanup or mutation.
            // Its owner tick performs stale-record release after native returns.
            return IsBindingCurrent(binding);
        }

        private void ReleaseViewIfCurrent(
            RemoteIndicatorView view,
            IndicatorState state,
            RemoteIndicatorBinding binding,
            RemoteIndicatorReceiveTicket ticket,
            PeerRecordReleaseReason reason)
        {
            if (ticket != null && IsRemoteIndicatorRecordCurrent(
                    ticket.Key, view, state, binding, ticket))
            {
                RemoteViews.Release(ticket.Key, reason);
            }
        }

        private void RetireRemoteBubbleIfOwned(
            RemoteIndicatorView view,
            InteractionBubbleGUI bubble,
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim)
        {
            if (view == null || claim == null ||
                !ReferenceEquals(view.Bubble, bubble) ||
                !ReferenceEquals(view.BubbleClaim, claim))
            {
                return;
            }
            RetireRemoteBubble(view);
        }

        internal static bool IsSharedRemoteBubbleObject(
            GameObject candidate,
            InteractionBubbleGUI capturedTemplate,
            GameObject capturedNativePrefab = null)
        {
            return RemoteBubbleNativeBindings.IsSharedBubbleObject(
                candidate, capturedTemplate, capturedNativePrefab);
        }

        internal static bool IsRemoteBubbleReferencedByAnyView(
            GameObject candidate)
        {
            if (candidate == null)
                return true;

            WorkIndicatorSync owner = Instance;
            PeerSessionRecordTable<RemoteIndicatorView> records =
                owner == null ? null : owner.remoteViews;
            if (records == null)
                return false;

            IReadOnlyList<PeerSessionRecordEntry<RemoteIndicatorView>> snapshot =
                records.SnapshotOrdered();
            for (int i = 0; i < snapshot.Count; i++)
            {
                RemoteIndicatorView view = snapshot[i].Record;
                if (view == null)
                    continue;
                if (ReferenceEquals(view.BubbleClaim?.GameObject, candidate))
                    return true;
                InteractionBubbleGUI bubble = view.Bubble;
                if (ReferenceEquals(bubble, null))
                    continue;
                try
                {
                    if (ReferenceEquals(bubble.gameObject, candidate))
                        return true;
                }
                catch
                {
                    // A destroyed native wrapper is not proof that the held
                    // peer view released its exact bubble reference.
                    return true;
                }
            }
            return false;
        }

        private void RetireRemoteBubble(RemoteIndicatorView view)
        {
            if (view == null)
                return;

            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                view.BubbleClaim;
            view.Bubble = null;
            view.BubbleClaim = null;
            view.BubbleStage = RemoteBubbleStage.None;
            if (claim != null)
            {
                WorkIndicatorRemoteBubbleDisposalPump.ReleaseAndQueue(claim);
            }
        }

        private void QueueRemoteBubbleDisposal(
            RemoteIndicatorView owner,
            InteractionBubbleGUI bubble)
        {
            if (owner == null)
                return;
            WorkIndicatorRemoteBubbleDisposalPump.ClaimReceipt claim =
                owner.BubbleClaim;
            if (claim == null || !ReferenceEquals(claim.Bubble, bubble))
                return;
            owner.Bubble = null;
            owner.BubbleClaim = null;
            owner.BubbleStage = RemoteBubbleStage.None;
            WorkIndicatorRemoteBubbleDisposalPump.ReleaseAndQueue(claim);
        }

        private void BeginRemoteBubbleNativeCall()
        {
            WorkIndicatorRemoteBubbleDisposalPump.BeginNativeCall();
        }

        private void EndRemoteBubbleNativeCall()
        {
            WorkIndicatorRemoteBubbleDisposalPump.EndNativeCall();
        }

        private void EnsureRemoteBubbleDisposalPump()
        {
            WorkIndicatorRemoteBubbleDisposalPump.Ensure();
        }
    }

    /// <summary>
    /// Persistent exact-clone cleanup custody independent of the sync
    /// component's lifetime. Its LateUpdate is the safe unwind point for native
    /// widget work that continued after a progress getter returned.
    /// </summary>
    public sealed class WorkIndicatorRemoteBubbleDisposalPump : MonoBehaviour
    {
        internal sealed class ClaimReceipt
        {
            public GameObject GameObject;
            public InteractionBubbleGUI Bubble;
            public InteractionBubbleGUI CapturedTemplate;
            public GameObject CapturedNativePrefab;
            public bool Active;
        }

        private sealed class PendingDisposal
        {
            public ClaimReceipt Claim;
            public int EarliestFrame;
        }

        private const int ClaimCapacity = WorldEntryLoadAttempt.MaxRosterCount - 1;
        private const int PendingCapacity = ClaimCapacity * 2;
        private static readonly ClaimReceipt[] activeClaims =
            new ClaimReceipt[ClaimCapacity];
        private static readonly PendingDisposal[] pending =
            new PendingDisposal[PendingCapacity];
        private static WorkIndicatorRemoteBubbleDisposalPump instance;
        private static int activeClaimCount;
        private static int pendingCount;
        private static int nativeCallDepth;
        private static int progressGetterDepth;

        internal static WorkIndicatorRemoteBubbleDisposalPump Instance => instance;
        internal static bool HasPendingDisposals => pendingCount != 0;
        internal static bool IsNativeCallActive =>
            nativeCallDepth != 0 || progressGetterDepth != 0;

        internal static void Ensure()
        {
            if (instance != null)
                return;

            var root = new GameObject("WorkIndicatorRemoteBubbleDisposalPump");
            DontDestroyOnLoad(root);
            WorkIndicatorRemoteBubbleDisposalPump created =
                root.AddComponent<WorkIndicatorRemoteBubbleDisposalPump>();
            if (instance == null)
                instance = created;
        }

        internal static bool TryClaim(
            GameObject target,
            InteractionBubbleGUI bubble,
            InteractionBubbleGUI capturedTemplate,
            GameObject capturedNativePrefab,
            out ClaimReceipt claim)
        {
            claim = null;
            if (target == null || bubble == null ||
                !ReferenceEquals(target, bubble.gameObject) ||
                instance == null ||
                WorkIndicatorSync.IsSharedRemoteBubbleObject(
                    target, capturedTemplate, capturedNativePrefab) ||
                WorkIndicatorSync.IsRemoteBubbleReferencedByAnyView(target))
            {
                return false;
            }

            for (int i = 0; i < activeClaimCount; i++)
            {
                if (ReferenceEquals(activeClaims[i]?.GameObject, target))
                    return false;
            }
            for (int i = 0; i < pendingCount; i++)
            {
                if (ReferenceEquals(pending[i]?.Claim?.GameObject, target))
                    return false;
            }
            if (activeClaimCount >= activeClaims.Length)
            {
                CoopMod.Logger.LogError(
                    "[WorkIndicatorSync] Remote bubble claim capacity " +
                    "invariant failed; clone was left untouched.");
                return false;
            }

            claim = new ClaimReceipt
            {
                GameObject = target,
                Bubble = bubble,
                CapturedTemplate = capturedTemplate,
                CapturedNativePrefab = capturedNativePrefab,
                Active = true
            };
            activeClaims[activeClaimCount++] = claim;
            return true;
        }

        internal static void ReleaseClaim(ClaimReceipt claim)
        {
            RemoveActiveClaim(claim);
        }

        internal static void ReleaseAndQueue(ClaimReceipt claim)
        {
            if (claim == null)
                return;
            RemoveActiveClaim(claim);
            if (claim.GameObject == null || ReferenceEquals(claim.Bubble, null))
                return;

            for (int i = 0; i < pendingCount; i++)
            {
                if (ReferenceEquals(pending[i]?.Claim, claim))
                    return;
            }
            if (pendingCount >= pending.Length)
            {
                CoopMod.Logger.LogError(
                    "[WorkIndicatorSync] Deferred bubble disposal capacity " +
                    "invariant failed; clone was left untouched.");
                return;
            }

            pending[pendingCount++] = new PendingDisposal
            {
                Claim = claim,
                EarliestFrame = Time.frameCount + 1
            };
        }

        private static void RemoveActiveClaim(ClaimReceipt claim)
        {
            if (claim == null)
                return;
            for (int i = 0; i < activeClaimCount; i++)
            {
                if (!ReferenceEquals(activeClaims[i], claim))
                    continue;
                activeClaimCount--;
                if (i < activeClaimCount)
                {
                    Array.Copy(activeClaims, i + 1, activeClaims,
                        i, activeClaimCount - i);
                    activeClaims[activeClaimCount] = null;
                }
                else
                {
                    activeClaims[i] = null;
                }
                break;
            }
            claim.Active = false;
        }

        internal static void BeginNativeCall()
        {
            nativeCallDepth++;
        }

        internal static void EndNativeCall()
        {
            if (nativeCallDepth > 0)
                nativeCallDepth--;
        }

        internal static void BeginProgressGetter()
        {
            progressGetterDepth++;
        }

        internal static void EndProgressGetter()
        {
            if (progressGetterDepth > 0)
                progressGetterDepth--;
        }

        private void Awake()
        {
            if (instance != null && !ReferenceEquals(instance, this))
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
        }

        private void LateUpdate()
        {
            Drain();
        }

        private static bool CanDispose(ClaimReceipt claim)
        {
            if (claim == null || claim.Active || claim.GameObject == null ||
                ReferenceEquals(claim.Bubble, null) ||
                WorkIndicatorSync.IsSharedRemoteBubbleObject(
                    claim.GameObject, claim.CapturedTemplate,
                    claim.CapturedNativePrefab) ||
                WorkIndicatorSync.IsRemoteBubbleReferencedByAnyView(
                    claim.GameObject))
            {
                return false;
            }

            if (claim.Bubble != null &&
                !ReferenceEquals(claim.GameObject, claim.Bubble.gameObject))
            {
                return false;
            }

            for (int i = 0; i < activeClaimCount; i++)
            {
                if (ReferenceEquals(activeClaims[i]?.GameObject,
                    claim.GameObject))
                {
                    return false;
                }
            }
            for (int i = 0; i < pendingCount; i++)
            {
                ClaimReceipt other = pending[i]?.Claim;
                if (other != null && !ReferenceEquals(other, claim) &&
                    ReferenceEquals(other.GameObject, claim.GameObject))
                {
                    return false;
                }
            }
            return true;
        }

        private static void Drain()
        {
            if (nativeCallDepth != 0 || progressGetterDepth != 0)
                return;

            for (int i = 0; i < pendingCount; i++)
            {
                PendingDisposal item = pending[i];
                if (item == null || Time.frameCount < item.EarliestFrame)
                    return;

                pending[i] = null;
                pendingCount--;
                if (i < pendingCount)
                {
                    Array.Copy(pending, i + 1, pending, i, pendingCount - i);
                    pending[pendingCount] = null;
                }
                i--;

                ClaimReceipt claim = item.Claim;
                if (!CanDispose(claim))
                    continue;

                GameObject target = claim.GameObject;
                BeginNativeCall();
                try
                {
                    if (CanDispose(claim) && target != null && target.activeSelf)
                        target.SetActive(false);
                    // SetActive can run arbitrary callbacks which may adopt the
                    // object as a shared target. Recheck every exact claim.
                    if (CanDispose(claim) && target != null)
                        Destroy(target);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[WorkIndicatorSync] Could not dispose an owned remote " +
                        $"bubble: {ex.Message}");
                }
                finally
                {
                    EndNativeCall();
                }

                if (nativeCallDepth != 0 || progressGetterDepth != 0)
                    return;
            }
        }
    }
}
