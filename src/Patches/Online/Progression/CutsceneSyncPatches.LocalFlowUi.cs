using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CutsceneSyncPatches
    {
        private static readonly FieldInfo LocalBubbleContinuationField =
            AccessTools.Field(typeof(BaseBubbleGUI), "on_disappeared");
        private static readonly FieldInfo LocalAnswerContinuationField =
            AccessTools.Field(typeof(MultiAnswerGUI), "_on_chosen");

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.ShowMessage),
            new Type[]
            {
                typeof(long), typeof(string), typeof(Transform),
                typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool),
                typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool),
                typeof(SmartSpeechEngine.VoiceID)
            })]
        [HarmonyPrefix]
        internal static void SpeechBubbleGUI_LocalFlowUi_Prefix(
            long speaker_id,
            GJCommons.VoidDelegate on_disappeared,
            out LocalNativeFlowUiInvocation __state)
        {
            object priorWidget = null;
            if (SpeechBubbleGUI.all != null &&
                SpeechBubbleGUI.all.TryGetValue(speaker_id, out var bubble))
            {
                priorWidget = bubble;
            }
            __state = BeginLocalNativeFlowUiInvocation(
                "speech:" + speaker_id.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                priorWidget,
                on_disappeared);
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.ShowMessage),
            new Type[]
            {
                typeof(long), typeof(string), typeof(Transform),
                typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool),
                typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool),
                typeof(SmartSpeechEngine.VoiceID)
            })]
        [HarmonyPostfix]
        internal static void SpeechBubbleGUI_LocalFlowUi_Postfix(
            long speaker_id,
            GJCommons.VoidDelegate on_disappeared,
            bool __runOriginal,
            LocalNativeFlowUiInvocation __state)
        {
            if (!__runOriginal || SpeechBubbleGUI.all == null ||
                !SpeechBubbleGUI.all.TryGetValue(speaker_id, out var bubble) ||
                bubble == null)
            {
                return;
            }

            CaptureLocalNativeFlowUiToken(
                __state,
                on_disappeared,
                bubble,
                __runOriginal);
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.ShowAnswers),
            new Type[]
            {
                typeof(List<AnswerVisualData>), typeof(Transform),
                typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool),
                typeof(GJCommons.VoidDelegate), typeof(WorldGameObject)
            })]
        [HarmonyPrefix]
        internal static void MultiAnswerGUI_LocalFlowUi_Prefix(
            MultiAnswerGUI.MultiAnswerResult on_chosen,
            out LocalNativeFlowUiInvocation __state)
        {
            __state = BeginLocalNativeFlowUiInvocation(
                "multi-answer",
                OnlineDialoguePatches.GetCurrentMultiAnswer(),
                on_chosen);
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.ShowAnswers),
            new Type[]
            {
                typeof(List<AnswerVisualData>), typeof(Transform),
                typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool),
                typeof(GJCommons.VoidDelegate), typeof(WorldGameObject)
            })]
        [HarmonyPostfix]
        internal static void MultiAnswerGUI_LocalFlowUi_Postfix(
            MultiAnswerGUI.MultiAnswerResult on_chosen,
            bool __runOriginal,
            LocalNativeFlowUiInvocation __state)
        {
            if (!__runOriginal)
                return;

            MultiAnswerGUI menu = OnlineDialoguePatches.GetCurrentMultiAnswer();
            if (menu == null || !menu.gameObject.activeInHierarchy)
                return;

            CaptureLocalNativeFlowUiToken(
                __state,
                on_chosen,
                menu,
                __runOriginal);
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.DestroyBubble))]
        [HarmonyPrefix]
        internal static void SpeechBubbleGUI_LocalFlowUiDestroyed_Prefix(
            SpeechBubbleGUI __instance,
            out LocalNativeFlowUiToken[] __state)
        {
            __state = SnapshotLocalNativeFlowUiTokensForWidget(__instance);
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.DestroyBubble))]
        [HarmonyPostfix]
        internal static void SpeechBubbleGUI_LocalFlowUiDestroyed_Postfix(
            LocalNativeFlowUiToken[] __state)
        {
            RemoveExactLocalNativeFlowUiTokens(__state);
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.HideAnyctive))]
        [HarmonyPrefix]
        internal static void MultiAnswerGUI_LocalFlowUiHide_Prefix(
            out LocalNativeFlowUiToken[] __state)
        {
            __state = SnapshotLocalNativeFlowUiTokensForWidget(
                OnlineDialoguePatches.GetCurrentMultiAnswer());
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.HideAnyctive))]
        [HarmonyPostfix]
        internal static void MultiAnswerGUI_LocalFlowUiHide_Postfix(
            LocalNativeFlowUiToken[] __state)
        {
            RemoveExactLocalNativeFlowUiTokens(__state);
        }

        private static void RemoveExactLocalNativeFlowUiTokens(
            LocalNativeFlowUiToken[] tokens)
        {
            if (tokens == null)
                return;
            foreach (LocalNativeFlowUiToken token in tokens)
                RemoveLocalNativeFlowUiToken(token);
        }

        private static void CaptureLocalNativeFlowUiToken(
            LocalNativeFlowUiInvocation invocation,
            Delegate continuation,
            object widget,
            bool originalExecuted)
        {
            if (!originalExecuted || invocation == null ||
                processingRemoteDepth > 0 ||
                HostAuthorityInteractionSync.IsApplyingZeroHpMutation ||
                SyncBehaviour.GlobalRemoteApplyActive ||
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
            {
                return;
            }

            if (!LocalNativeFlowUiProvenance.TryResolve(
                    continuation,
                    out LocalNativeFlowUiProvenance receipt) ||
                receipt == null ||
                !ReferenceEquals(receipt.Continuation, continuation))
            {
                return;
            }

            if ((widget is SpeechBubbleGUI &&
                 receipt.Kind != LocalNativeFlowUiKind.SpeechDisappearance) ||
                (widget is MultiAnswerGUI &&
                 receipt.Kind != LocalNativeFlowUiKind.MultiAnswerSelection) ||
                (!(widget is SpeechBubbleGUI) && !(widget is MultiAnswerGUI)))
            {
                return;
            }

            try
            {
                FlowScriptController controller = receipt.Controller;
                Graph graph = receipt.Graph;
                CustomFlowScript source = controller == null
                    ? null
                    : controller.GetComponent<CustomFlowScript>();
                if (source == null || controller == null || graph == null ||
                    !nativeFlowLifetimes.TryGetValue(source, out var lifetime) ||
                    lifetime == null || lifetime.Promoted?.MirrorsRemoteExecution == true)
                {
                    return;
                }

                RemoteCutscenePresentationHooks hooks =
                    CreateRemoteCutscenePresentationHooks();
                Transform sourceParentAtCapture = source.transform.parent;
                LocalNativeFlowUiBindingReads bindingReads =
                    CreateNativeLocalFlowUiBindingReads(
                        widget,
                        continuation,
                        receipt,
                        source,
                        controller,
                        graph,
                        lifetime,
                        sourceParentAtCapture);
                if (bindingReads == null)
                    return;

                Func<bool> isCurrentBinding = () =>
                    IsCurrentLocalNativeFlowUiBinding(bindingReads) &&
                    IsLocalNativeFlowUiLifetimeCurrent(lifetime, hooks);
                TryCompleteLocalNativeFlowUiInvocation(
                    invocation,
                    originalExecuted,
                    widget,
                    continuation,
                    receipt,
                    receipt.IsCurrent,
                    isCurrentBinding,
                    source,
                    lifetime,
                    hooks,
                    out LocalNativeFlowUiToken _);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Could not bind exact native dialogue UI " +
                    "to its local FlowScript lifetime: " + ex.Message);
            }
        }

        private static LocalNativeFlowUiBindingReads
            CreateNativeLocalFlowUiBindingReads(
            object widget,
            Delegate continuation,
            LocalNativeFlowUiProvenance receipt,
            CustomFlowScript source,
            FlowScriptController controller,
            Graph graph,
            NativeFlowScriptLifetime lifetime,
            Transform sourceParentAtCapture)
        {
            if (receipt == null || source == null || controller == null ||
                graph == null || lifetime == null ||
                !ReferenceEquals(receipt.Continuation, continuation) ||
                !nativeFlowLifetimes.TryGetValue(source, out var registered) ||
                !ReferenceEquals(registered, lifetime))
            {
                return null;
            }

            return new LocalNativeFlowUiBindingReads
                {
                    Widget = widget,
                    ReadCurrentWidget = () =>
                        IsNativeLocalFlowUiWidgetCurrent(
                            widget, continuation, receipt.Kind)
                                ? widget
                                : null,
                    ReadWidgetVisible = () =>
                        IsNativeLocalFlowUiWidgetVisible(widget),
                    ReadWidgetActive = () =>
                        IsNativeLocalFlowUiWidgetActive(widget),
                    Continuation = continuation,
                    ReadReceiptContinuation = () => receipt.Continuation,
                    ReadCurrentWidgetContinuation = () =>
                        GetNativeLocalFlowUiWidgetContinuation(
                            widget, receipt.Kind),
                    Source = source,
                    ReadRegisteredSource = () =>
                        nativeFlowLifetimes.TryGetValue(source,
                            out var currentLifetime)
                                ? currentLifetime.Source
                                : null,
                    ReadCurrentSourceComponent = () =>
                        controller.GetComponent<CustomFlowScript>(),
                    Graph = graph,
                    ReadReceiptGraph = () => receipt.Graph,
                    Controller = controller,
                    ReadReceiptController = () => receipt.Controller,
                    ReadCurrentGraphAgent = () => graph.agent,
                    ReadCurrentControllerGraph = () => controller.graph,
                    SourceGameObject = source.gameObject,
                    ReadControllerGameObject = () => controller.gameObject,
                    ReadReceiptSourceWorldGameObject = () =>
                        receipt.SourceWorldGameObject,
                    SourceTransformParent = sourceParentAtCapture,
                    ReadCurrentSourceTransformParent = () =>
                        source.transform.parent,
                    ReadSourceEnabled = () => source.enabled,
                    ReadSourceStarted = () => source.started,
                    ReadSourceActive = () =>
                        source.gameObject.activeInHierarchy,
                    ReadControllerEnabled = () => controller.enabled,
                    ReadControllerActive = () =>
                        controller.gameObject.activeInHierarchy,
                    ReadGraphRunning = () => graph.isRunning,
                    ReadGraphPaused = () => graph.isPaused,
                    ReadReceiptIsCurrent = receipt.IsCurrent
                };
        }

        private static bool IsNativeLocalFlowUiWidgetVisible(object widget)
        {
            IReadOnlyCollection<object> visible =
                OnlineDialoguePatches.GetVisibleLocalDialogueWidgets();
            if (visible == null)
                return false;
            foreach (object visibleWidget in visible)
            {
                if (ReferenceEquals(visibleWidget, widget))
                    return true;
            }
            return false;
        }

        private static bool IsNativeLocalFlowUiWidgetCurrent(
            object widget,
            Delegate continuation,
            LocalNativeFlowUiKind kind)
        {
            if (widget == null || continuation == null)
                return false;

            if (kind == LocalNativeFlowUiKind.SpeechDisappearance)
            {
                if (!(widget is SpeechBubbleGUI bubble) ||
                    SpeechBubbleGUI.all == null ||
                    LocalBubbleContinuationField == null)
                {
                    return false;
                }

                bool currentBubble = false;
                foreach (SpeechBubbleGUI value in SpeechBubbleGUI.all.Values)
                {
                    if (ReferenceEquals(value, bubble))
                    {
                        currentBubble = true;
                        break;
                    }
                }

                return currentBubble &&
                       ReferenceEquals(
                           LocalBubbleContinuationField.GetValue(bubble),
                           continuation);
            }

            if (kind == LocalNativeFlowUiKind.MultiAnswerSelection &&
                widget is MultiAnswerGUI menu &&
                LocalAnswerContinuationField != null)
            {
                return ReferenceEquals(
                           OnlineDialoguePatches.GetCurrentMultiAnswer(),
                           menu) &&
                       ReferenceEquals(
                           LocalAnswerContinuationField.GetValue(menu),
                           continuation);
            }

            return false;
        }

        private static Delegate GetNativeLocalFlowUiWidgetContinuation(
            object widget,
            LocalNativeFlowUiKind kind)
        {
            FieldInfo field = kind == LocalNativeFlowUiKind.SpeechDisappearance
                ? LocalBubbleContinuationField
                : kind == LocalNativeFlowUiKind.MultiAnswerSelection
                    ? LocalAnswerContinuationField
                    : null;
            return field?.GetValue(widget) as Delegate;
        }

        private static bool IsNativeLocalFlowUiWidgetActive(object widget)
        {
            if (widget is Component component)
                return component.gameObject != null &&
                       component.gameObject.activeInHierarchy;
            return false;
        }
    }
}
