using System;
using System.Reflection;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Correlates an accepted native menu callback with its internal function.
    /// Observes presentation identity only; never dispatches a story graph.
    /// </summary>
    [HarmonyPatch]
    internal static class DialogueBranchSyncPatches
    {
        private static readonly FieldInfo ChosenCallbackField =
            AccessTools.Field(typeof(MultiAnswerGUI), "_on_chosen");
        private static DialogueBranchChoice executingChoice;

        internal sealed class CallbackLease : IDisposable
        {
            private readonly MultiAnswerGUI menu;
            private readonly MultiAnswerGUI.MultiAnswerResult original;
            private readonly MultiAnswerGUI.MultiAnswerResult wrapped;
            private readonly DialogueBranchChoice choice;
            private bool invoked;
            private bool disposed;

            internal CallbackLease(
                MultiAnswerGUI menu,
                MultiAnswerGUI.MultiAnswerResult original,
                DialogueBranchChoice choice)
            {
                this.menu = menu;
                this.original = original;
                this.choice = choice;
                wrapped = Invoke;
                ChosenCallbackField.SetValue(menu, wrapped);
            }

            private void Invoke(string answer)
            {
                // A lease is confined to this exact native OnChosen invocation.
                // Nested/repeated callbacks cannot renew its branch attribution.
                bool observe = !disposed && !invoked && CanObserve() &&
                    ReferenceEquals(menu, OnlineDialoguePatches.GetCurrentMultiAnswer()) &&
                    string.Equals(answer, choice.AnswerId, StringComparison.Ordinal);
                invoked = true;
                if (!observe)
                    choice.Cancel();
                // A nested GUI callback supersedes the outer selection, even
                // when Unity reuses the same menu object for both lifetimes.
                executingChoice?.Cancel();
                executingChoice = observe ? choice : null;
                try
                {
                    original(answer);
                }
                catch
                {
                    choice.Cancel();
                    throw;
                }
                finally
                {
                    executingChoice = null;
                }
            }

            internal void Cancel() => choice.Cancel();

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                if (!invoked)
                    choice.Cancel();
                // Native callbacks may open a replacement menu on the same GUI.
                // Never restore the old delegate over that new menu's callback.
                if (menu != null && ReferenceEquals(
                        ChosenCallbackField.GetValue(menu), wrapped))
                {
                    ChosenCallbackField.SetValue(menu, original);
                }
            }
        }

        internal static CallbackLease WrapAcceptedChoice(
            MultiAnswerGUI menu,
            ulong menuOwner,
            ulong generation,
            string answer,
            CharacterActorContext chooser)
        {
            if (!CanObserve() || ChosenCallbackField == null ||
                !DialogueBranchChoice.TryCreate(
                    menu, OnlineDialoguePatches.GetCurrentMultiAnswer(),
                    menuOwner, generation, answer, chooser,
                    SteamUser.GetSteamID().m_SteamID, MainGame.me?.save,
                    out DialogueBranchChoice choice))
            {
                return null;
            }

            var original = ChosenCallbackField.GetValue(menu)
                as MultiAnswerGUI.MultiAnswerResult;
            return original == null ? null : new CallbackLease(menu, original, choice);
        }

        [HarmonyPatch(typeof(CustomFunctionEvent), nameof(CustomFunctionEvent.Invoke),
            new Type[] { typeof(Flow), typeof(object[]) })]
        [HarmonyPrefix]
        internal static void CustomFunctionEvent_Invoke_Prefix(CustomFunctionEvent __instance)
        {
            ObserveBranch(__instance);
        }

        [HarmonyPatch(typeof(CustomFunctionEvent), nameof(CustomFunctionEvent.InvokeAsync),
            new Type[] { typeof(Flow), typeof(FlowHandler), typeof(object[]) })]
        [HarmonyPrefix]
        internal static void CustomFunctionEvent_InvokeAsync_Prefix(CustomFunctionEvent __instance)
        {
            ObserveBranch(__instance);
        }

        private static void ObserveBranch(CustomFunctionEvent branch)
        {
            if (executingChoice == null || branch == null || !CanObserve())
                return;

            var controller = branch.graphAgent as FlowScriptController;
            var source = controller != null
                ? controller.GetComponent<CustomFlowScript>() : null;
            if (!IsLiveSource(source, controller, branch.graph) ||
                !executingChoice.TryBind(
                    source, branch.graph, source.script_name, branch.identifier,
                    MainGame.me?.save, Time.realtimeSinceStartup,
                    out DialogueBranchCandidate candidate))
            {
                return;
            }

            CutsceneSyncPatches.RecordSelectedDialogueBranch(candidate, source);
        }

        internal static bool IsExecutingChoice(DialogueBranchChoice choice) =>
            choice != null && ReferenceEquals(choice, executingChoice);

        internal static bool IsCurrentCandidate(DialogueBranchCandidate candidate, double ttl)
        {
            var source = candidate?.Source as CustomFlowScript;
            var controller = source != null
                ? source.GetComponent<FlowScriptController>() : null;
            return CanObserve() && IsLiveSource(source, controller, candidate?.Graph) &&
                string.Equals(candidate.ScriptName,
                    source.script_name + ":" + candidate.Choice.AnswerId,
                    StringComparison.Ordinal) &&
                candidate.CanPromote(source, controller.graph, MainGame.me?.save,
                    SteamUser.GetSteamID().m_SteamID, Time.realtimeSinceStartup, ttl);
        }

        private static bool IsLiveSource(
            CustomFlowScript source, FlowScriptController controller, object graph)
        {
            return source != null && source.enabled && source.started &&
                source.gameObject.activeInHierarchy && controller != null &&
                controller.enabled && controller.gameObject.activeInHierarchy &&
                controller.graph != null && ReferenceEquals(controller.graph, graph) &&
                ReferenceEquals(controller.graph.agent, controller) &&
                controller.graph.isRunning && !controller.graph.isPaused;
        }

        private static bool CanObserve() =>
            !OnlineDialoguePatches.IsApplyingRemoteDialogueChoice &&
            CutsceneSyncPatches.CanObserveSelectedDialogueBranch();

        internal static void Reset()
        {
            executingChoice?.Cancel();
            executingChoice = null;
            CutsceneSyncPatches.InvalidateSelectedDialogueBranch();
        }
    }
}
