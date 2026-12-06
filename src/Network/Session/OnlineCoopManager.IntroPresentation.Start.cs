using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.UI;
using NodeCanvas.Framework;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private sealed class RedEyeRemoteNameTagLease
        {
            internal ulong SteamId;
            internal SecondaryRemotePeer Record;
            internal PlayerComponent Player;
            internal WorldGameObject WorldObject;
            internal GameObject NameTagObject;
            internal PlayerNameTag NameTag;
            internal Transform PreviousTarget;
            internal Transform DialogueAnchor;
        }

        private static readonly FieldInfo GraphOwnerInstancesField =
            typeof(GraphOwner).GetField(
                "instances",
                BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class RedEyeIntroFormationStartAttempt
        {
            internal OnlineCoopManager Owner;
            internal MainGame Game;
            internal object Save;
            internal Transform WorldRoot;
            internal GameLoadSync LoadSync;
            internal object WorldEntryCycle;
            internal WorldEntryLoadAttempt WorldEntryAttempt;
            internal Transform ScriptParent;
            internal string ScriptName;
            internal CustomFlowScript Script;
            internal FlowScriptController ScriptController;
            internal object ScriptGraph;
            internal bool NativeGraphInstanceObserved;
            internal PlayerComponent Source;
            internal GameObject SourceRoot;
            internal Transform SourceTransform;
            internal WorldGameObject SourceWgo;
            internal Item SourceItem;
            internal SteamIdCharacterHandle LocalActor;
            internal CharacterHandleContinuation ActorContinuation;
            internal ulong SessionGeneration;
            internal PlayerComponent Presentation;
            internal GameObject PresentationRoot;
            internal Transform PresentationTransform;
            internal WorldGameObject PresentationWgo;
            internal Item PresentationItem;
            internal BaseCharacterComponent PresentationCharacter;
            internal GameObject NameTag;
            internal RedEyeIntroFormationState State;
        }

        private RedEyeIntroFormationStartAttempt redEyeIntroFormationStartAttempt;

        // The world entry whose loaded save already re-entered the intro phase
        // for its opening Red Eye scene; one entry per loaded world.
        private object loadedWorldRedEyeIntroCycle;

        /// <summary>
        /// A save made before the opening Red Eye scene finished starts that
        /// scene again once it loads, but only a new game enters the intro
        /// phase at world entry. Such a loaded world is still in its first
        /// intro, so enter the same intro phase a new game uses: the party
        /// formation, the dark-zone follow positioning and the intro dialogue
        /// rules then apply as they do for a new game. Called before the
        /// formation start is captured for the same script.
        /// </summary>
        internal void TryEnterLoadedWorldRedEyeIntro(string scriptName)
        {
            if (!IsOnlineCoopEnabled || redEyeIntroFormation != null ||
                redEyeIntroFormationStartAttempt != null)
                return;

            GameLoadSync loadSync = GameLoadSync.Instance;
            if (loadSync == null || loadSync.IsInIntroPhase ||
                !loadSync.IsLocalPlayerReady || loadSync.IsWaitingForSync)
                return;

            object worldEntryCycle = loadSync.CurrentWorldEntryCycle;
            WorldEntryLoadAttempt worldEntryAttempt =
                loadSync.CurrentWorldEntryAttempt;
            if (worldEntryCycle == null ||
                worldEntryAttempt?.IsNewGame == true ||
                ReferenceEquals(loadedWorldRedEyeIntroCycle, worldEntryCycle) ||
                !loadSync.OwnsNativeWorldEntryCycle(
                    worldEntryCycle, worldEntryAttempt))
                return;

            loadedWorldRedEyeIntroCycle = worldEntryCycle;
            // The saved spot of the other player no longer applies: the scene
            // teleports everyone into the dark, as in a new game.
            remotePositionSeededFromSidecar = false;
            CoopMod.Logger.LogInfo(
                $"[IntroFormation] '{scriptName}' started on a loaded world " +
                "that has not finished its first intro; entering the intro phase");
            loadSync.StartIntroPhase();
        }

        /// <summary>
        /// Pins the active loaded local actor and scene before GS creates the
        /// native FlowScript. The matching postfix must present that exact
        /// returned script before a proxy can be spawned.
        /// </summary>
        internal object TryCaptureRedEyeIntroFormationStart(string scriptName)
        {
            if (redEyeIntroFormation != null ||
                redEyeIntroFormationStartAttempt != null ||
                !IsOnlineCoopEnabled || string.IsNullOrEmpty(scriptName))
                return null;

            MainGame game = MainGame.me;
            GameLoadSync loadSync = GameLoadSync.Instance;
            if (game == null || loadSync == null)
                return null;

            Transform worldRoot = game.world_root;
            if (worldRoot == null)
                return null;
            object worldEntryCycle = loadSync.CurrentWorldEntryCycle;
            WorldEntryLoadAttempt worldEntryAttempt =
                loadSync.CurrentWorldEntryAttempt;
            WorldGameObject sourceWgo = game.player;
            if (sourceWgo == null)
                return null;
            PlayerComponent source = sourceWgo.GetComponent<PlayerComponent>();
            if (!loadSync.IsInIntroPhase || !loadSync.IsLocalPlayerReady ||
                loadSync.IsWaitingForSync ||
                !loadSync.OwnsNativeWorldEntryCycle(
                    worldEntryCycle, worldEntryAttempt) || source == null ||
                !ReferenceEquals(source, localPlayer) ||
                !ReferenceEquals(sourceWgo, source.wgo) ||
                !ReferenceEquals(sourceWgo.gameObject, source.gameObject) ||
                sourceWgo.data == null || !sourceWgo.is_player ||
                !ReferenceEquals(source.transform.parent, worldRoot))
                return null;

            var attempt = new RedEyeIntroFormationStartAttempt
            {
                Owner = this,
                Game = game,
                Save = game.save,
                WorldRoot = worldRoot,
                LoadSync = loadSync,
                WorldEntryCycle = worldEntryCycle,
                WorldEntryAttempt = worldEntryAttempt,
                ScriptName = scriptName,
                Source = source,
                SourceRoot = source.gameObject,
                SourceTransform = source.transform,
                SourceWgo = sourceWgo,
                SourceItem = sourceWgo.data
            };
            redEyeIntroFormationStartAttempt = attempt;

            try
            {
                if (!SteamIdCharacterResolver.TryResolveLocal(
                        out SteamIdCharacterHandle actor,
                        out CharacterHandleFailure _) ||
                    actor == null ||
                    !SteamIdCharacterResolver.TryCapture(
                        actor,
                        out CharacterHandleContinuation continuation,
                        out CharacterHandleFailure _))
                {
                    CancelRedEyeIntroFormationStart(attempt);
                    return null;
                }

                attempt.LocalActor = actor;
                attempt.ActorContinuation = continuation;
                attempt.SessionGeneration =
                    SteamIdCharacterResolver.SessionGeneration;
                if (!SteamIdCharacterResolver.IsPassivelyCurrent(
                        actor, continuation, attempt.SessionGeneration) ||
                    !IsRedEyeIntroFormationStartReferencesCurrent(attempt))
                {
                    CancelRedEyeIntroFormationStart(attempt);
                    return null;
                }

                return attempt;
            }
            catch
            {
                CancelRedEyeIntroFormationStart(attempt);
                return null;
            }
        }

        /// <summary>
        /// Completes a captured start only for the exact global script returned
        /// by GS.RunFlowScript. Native actor creation and Steam lookups are
        /// callback boundaries, so the captured identities are rechecked after them.
        /// </summary>
        internal void BeginRedEyeIntroFormation(
            string scriptName,
            CustomFlowScript script,
            object capturedStart)
        {
            if (!(capturedStart is RedEyeIntroFormationStartAttempt attempt) ||
                !ReferenceEquals(attempt.Owner, this) ||
                !ReferenceEquals(attempt, redEyeIntroFormationStartAttempt))
                return;

            bool started = false;
            try
            {
                if (script == null)
                    return;
                FlowScriptController controller =
                    script.GetComponent<FlowScriptController>();
                if (controller == null ||
                    controller.graph == null ||
                    !string.Equals(scriptName, attempt.ScriptName,
                        StringComparison.Ordinal) ||
                    !string.Equals(script.script_name, attempt.ScriptName,
                        StringComparison.Ordinal) ||
                    !script.started || !script.enabled ||
                    script.transform.parent == null)
                    return;

                attempt.Script = script;
                attempt.ScriptController = controller;
                attempt.ScriptGraph = controller.graph;
                attempt.ScriptParent = script.transform.parent;
                if (!IsRedEyeIntroFormationStartCurrent(attempt))
                    return;

                // Native SpawnPlayer(false) still assigns WGO.is_player=true.
                // Keep that native flag: SaveSceneToMe omits every WGO with it,
                // even after this presentation object's display name changes.
                PlayerComponent presentation = SpawnSessionActor();
                if (presentation == null ||
                    !TryPinRedEyePresentation(attempt, presentation) ||
                    !IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;

                CSteamID localSteamId =
                    new CSteamID(attempt.LocalActor.SteamId);
                string displayName =
                    NameTagManager.GetSteamDisplayName(localSteamId);
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;

                attempt.PresentationRoot.name =
                    $"IntroPresentationPlayer_{localSteamId.m_SteamID}";
                attempt.PresentationTransform.position =
                    attempt.SourceTransform.position;

                if (!IsRedEyeIntroFormationDataTargetCurrent(attempt))
                    return;
                attempt.PresentationWgo.unique_id =
                    -2000000000L -
                    (long)(localSteamId.m_SteamID % 900000000UL);
                if (!IsRedEyeIntroFormationDataTargetCurrent(attempt))
                    return;
                attempt.PresentationItem.SetParam(
                    "speed", LazyConsts.PLAYER_SPEED);
                if (!IsRedEyeIntroFormationDataTargetCurrent(attempt))
                    return;
                attempt.PresentationItem.SetInventorySize(0);
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;

                BaseCharacterComponent character =
                    attempt.PresentationCharacter;
                character.can_be_locally_controlled = false;
                character.control_enabled = false;
                // The vanilla Red Eye flow places the stranger to the right
                // of the player and explicitly makes the player face right.
                character.LookAt(Direction.Right);
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                character.OnStopped();

                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                DisableRemoteSimulation(presentation);
                CameraTools.RemoveFromCameraTargets(
                    attempt.PresentationTransform, 0f);
                SetLayerRecursive(
                    attempt.PresentationRoot, attempt.SourceRoot.layer);

                ChunkedGameObject chunked =
                    attempt.PresentationRoot.GetComponent<ChunkedGameObject>();
                if (chunked != null)
                    chunked.always_active = true;

                if (!IsRedEyeIntroFormationStartCurrent(attempt))
                    return;
                var cosmeticsDriver =
                    attempt.PresentationRoot.AddComponent<PlayerCosmeticsDriver>();
                if (cosmeticsDriver == null ||
                    !IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                cosmeticsDriver.Initialize();
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                PlayerCosmetics cosmetics =
                    CosmeticsSync.Instance?.LocalCosmetics ??
                    PlayerCosmetics.Default;
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                cosmeticsDriver.SetCosmetics(cosmetics);

                attempt.NameTag = NameTagManager.CreateNameTag(
                    attempt.PresentationRoot, displayName, localSteamId);
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                CopySortingLayer(attempt.Source, presentation);
                if (!IsRedEyeIntroFormationStartCurrent(attempt) ||
                    IsRedEyeIntroPresentationAdopted(attempt))
                    return;

                Transform bubbleAnchor = attempt.SourceWgo.bubble_pos_tf;
                var state = new RedEyeIntroFormationState
                {
                    StartAttempt = attempt,
                    LocalSourcePlayer = attempt.Source,
                    LocalPresentationPlayer = presentation,
                    Script = attempt.Script,
                    LocalNameTag = attempt.NameTag,
                    LocalBubbleAnchor = bubbleAnchor,
                    OriginalBubbleAnchorLocalPosition =
                        bubbleAnchor != null
                            ? bubbleAnchor.localPosition
                            : Vector3.zero,
                    StartedAt = Time.realtimeSinceStartup,
                    ScriptName = attempt.ScriptName
                };
                Renderer[] renderers =
                    attempt.Source.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer != null)
                        state.HiddenRenderers.Add(
                            new KeyValuePair<Renderer, bool>(
                                renderer, renderer.enabled));
                }

                if (!IsRedEyeIntroFormationStartCurrent(attempt))
                    return;
                if (IsRedEyeIntroPresentationAdopted(attempt))
                    return;
                attempt.State = state;
                redEyeIntroFormation = state;
                for (int i = 0; i < state.HiddenRenderers.Count; i++)
                {
                    Renderer renderer = state.HiddenRenderers[i].Key;
                    if (renderer != null)
                        renderer.enabled = false;
                }

                if (!IsRedEyeIntroFormationStartCurrent(attempt))
                    return;
                started = true;
                CoopMod.Logger.LogInfo(
                    $"[IntroFormation] Started '{attempt.ScriptName}' with deterministic party slots");
            }
            catch (Exception ex)
            {
                try
                {
                    CoopMod.Logger.LogError(
                        $"[IntroFormation] Failed to start Red Eye formation: {ex}");
                }
                catch
                {
                    // Cleanup still runs when diagnostics fail.
                }
            }
            finally
            {
                if (!started)
                    AbortRedEyeIntroFormationStart(attempt);
                CancelRedEyeIntroFormationStart(attempt);
            }
        }

        internal void CancelRedEyeIntroFormationStart(object capturedStart)
        {
            if (capturedStart is RedEyeIntroFormationStartAttempt attempt &&
                ReferenceEquals(redEyeIntroFormationStartAttempt, attempt))
                redEyeIntroFormationStartAttempt = null;
        }

        private bool TryPinRedEyePresentation(
            RedEyeIntroFormationStartAttempt attempt,
            PlayerComponent presentation)
        {
            if (presentation == null)
            {
                attempt.Presentation = presentation;
                return false;
            }

            attempt.Presentation = presentation;
            attempt.PresentationRoot = presentation.gameObject;
            attempt.PresentationTransform = presentation.transform;
            attempt.PresentationWgo = presentation.wgo;
            attempt.PresentationItem = attempt.PresentationWgo?.data;
            attempt.PresentationCharacter =
                attempt.PresentationWgo?.components?.character;
            return IsRedEyeIntroFormationStartCurrent(attempt);
        }

        private bool IsRedEyeIntroFormationStartCurrent(
            RedEyeIntroFormationStartAttempt attempt)
        {
            if (attempt == null ||
                !IsRedEyeIntroFormationStartReferencesCurrent(attempt) ||
                !IsRedEyeIntroFormationActorCurrent(attempt))
                return false;

            if (ReferenceEquals(attempt.Presentation, null))
                return true;
            if (attempt.Presentation == null)
                return false;

            return attempt.PresentationRoot != null &&
                attempt.PresentationTransform != null &&
                attempt.PresentationWgo != null &&
                attempt.PresentationItem != null &&
                attempt.PresentationCharacter != null &&
                !ReferenceEquals(attempt.Presentation, attempt.Source) &&
                !ReferenceEquals(attempt.PresentationRoot, attempt.SourceRoot) &&
                !ReferenceEquals(attempt.PresentationTransform,
                    attempt.SourceTransform) &&
                !ReferenceEquals(attempt.PresentationWgo, attempt.SourceWgo) &&
                !ReferenceEquals(attempt.PresentationItem, attempt.SourceItem) &&
                !attempt.Presentation.is_local_player &&
                attempt.PresentationWgo.is_player &&
                ReferenceEquals(attempt.Presentation.gameObject,
                    attempt.PresentationRoot) &&
                ReferenceEquals(attempt.Presentation.transform,
                    attempt.PresentationTransform) &&
                ReferenceEquals(attempt.Presentation.wgo,
                    attempt.PresentationWgo) &&
                ReferenceEquals(attempt.PresentationWgo.gameObject,
                    attempt.PresentationRoot) &&
                ReferenceEquals(attempt.PresentationWgo.data,
                    attempt.PresentationItem) &&
                ReferenceEquals(attempt.PresentationWgo.components?.character,
                    attempt.PresentationCharacter) &&
                ReferenceEquals(attempt.PresentationTransform.parent,
                    attempt.WorldRoot);
        }

        private bool IsRedEyeIntroFormationDataTargetCurrent(
            RedEyeIntroFormationStartAttempt attempt)
        {
            return IsRedEyeIntroFormationStartCurrent(attempt) &&
                !IsRedEyeIntroPresentationAdopted(attempt) &&
                attempt.PresentationRoot.GetComponent<PlayerComponent>() ==
                    attempt.Presentation &&
                attempt.PresentationRoot.GetComponent<WorldGameObject>() ==
                    attempt.PresentationWgo &&
                attempt.PresentationWgo.data == attempt.PresentationItem;
        }

        private bool IsRedEyeIntroFormationStartReferencesCurrent(
            RedEyeIntroFormationStartAttempt attempt,
            bool requireStartReservation = true,
            bool requireActiveIntro = true,
            bool allowNativeGraphInstance = false)
        {
            if (attempt == null || attempt.Game == null ||
                attempt.WorldRoot == null || attempt.LoadSync == null ||
                attempt.Source == null || attempt.SourceRoot == null ||
                attempt.SourceTransform == null || attempt.SourceWgo == null)
                return false;

            if (!(ReferenceEquals(attempt.Owner, this) &&
                (!requireStartReservation ||
                 ReferenceEquals(redEyeIntroFormationStartAttempt, attempt)) &&
                ReferenceEquals(Instance, this) && IsOnlineCoopEnabled &&
                (attempt.State == null
                    ? redEyeIntroFormation == null
                    : ReferenceEquals(redEyeIntroFormation, attempt.State)) &&
                ReferenceEquals(MainGame.me, attempt.Game) &&
                ReferenceEquals(attempt.Game.save, attempt.Save) &&
                ReferenceEquals(attempt.Game.world_root, attempt.WorldRoot) &&
                ReferenceEquals(GameLoadSync.Instance, attempt.LoadSync) &&
                (!requireActiveIntro ||
                 (attempt.LoadSync.IsInIntroPhase &&
                  attempt.LoadSync.IsLocalPlayerReady &&
                  !attempt.LoadSync.IsWaitingForSync)) &&
                attempt.LoadSync.OwnsNativeWorldEntryCycle(
                    attempt.WorldEntryCycle, attempt.WorldEntryAttempt) &&
                ReferenceEquals(attempt.LoadSync.CurrentWorldEntryCycle,
                    attempt.WorldEntryCycle) &&
                ReferenceEquals(localPlayer, attempt.Source) &&
                ReferenceEquals(attempt.Game.player, attempt.SourceWgo) &&
                ReferenceEquals(attempt.Source.gameObject,
                    attempt.SourceRoot) &&
                ReferenceEquals(attempt.Source.transform,
                    attempt.SourceTransform) &&
                ReferenceEquals(attempt.Source.wgo, attempt.SourceWgo) &&
                ReferenceEquals(attempt.SourceWgo.gameObject,
                    attempt.SourceRoot) &&
                ReferenceEquals(attempt.SourceWgo.data, attempt.SourceItem) &&
                attempt.SourceWgo.is_player &&
                ReferenceEquals(attempt.SourceTransform.parent,
                    attempt.WorldRoot)))
                return false;

            if (ReferenceEquals(attempt.Script, null))
                return true;
            if (attempt.Script == null)
                return false;

            FlowScriptController controller = attempt.ScriptController;
            if (controller == null)
                return false;
            object currentGraph = controller.graph;
            if (!attempt.Script.enabled || !attempt.Script.started ||
                currentGraph == null ||
                !ReferenceEquals(controller.gameObject,
                    attempt.Script.gameObject) ||
                !string.Equals(attempt.Script.script_name,
                    attempt.ScriptName, StringComparison.Ordinal) ||
                !ReferenceEquals(attempt.Script.transform.parent,
                    attempt.ScriptParent))
                return false;

            if (ReferenceEquals(currentGraph, attempt.ScriptGraph))
                return true;

            // GraphOwner.StartBehaviour replaces the resource with a cloned
            // runtime graph on the same controller. Observe that one native
            // transition only from the first live formation Update; later graph
            // swaps and all script/scene swaps remain stale.
            if (!allowNativeGraphInstance ||
                attempt.NativeGraphInstanceObserved ||
                !IsNativeGraphInstanceForController(
                    controller, attempt.ScriptGraph, currentGraph))
                return false;

            attempt.ScriptGraph = currentGraph;
            attempt.NativeGraphInstanceObserved = true;
            return true;
        }

        private static bool IsNativeGraphInstanceForController(
            FlowScriptController controller,
            object sourceValue,
            object runtimeValue)
        {
            if (controller == null ||
                !(sourceValue is Graph sourceGraph) ||
                !(runtimeValue is Graph runtimeGraph) ||
                GraphOwnerInstancesField == null)
                return false;

            var instances = GraphOwnerInstancesField.GetValue(controller)
                as Dictionary<Graph, Graph>;
            return instances != null &&
                instances.TryGetValue(sourceGraph, out Graph ownedGraph) &&
                ReferenceEquals(ownedGraph, runtimeGraph) &&
                ReferenceEquals(runtimeGraph.agent, controller);
        }

        private bool IsRedEyeIntroFormationActorCurrent(
            RedEyeIntroFormationStartAttempt attempt)
        {
            return attempt?.LocalActor != null &&
                attempt.ActorContinuation != null &&
                attempt.SessionGeneration != 0UL &&
                SteamIdCharacterResolver.IsPassivelyCurrent(
                    attempt.LocalActor,
                    attempt.ActorContinuation,
                    attempt.SessionGeneration);
        }

        private bool IsRedEyeIntroFormationStateCurrent(
            RedEyeIntroFormationState state,
            bool requireActiveIntro = true,
            bool allowNativeGraphInstance = false)
        {
            RedEyeIntroFormationStartAttempt attempt = state?.StartAttempt;
            return state != null &&
                ReferenceEquals(redEyeIntroFormation, state) &&
                ReferenceEquals(attempt?.State, state) &&
                redEyeIntroFormationStartAttempt == null &&
                IsRedEyeIntroFormationStartReferencesCurrent(
                    attempt,
                    requireStartReservation: false,
                    requireActiveIntro: requireActiveIntro,
                    allowNativeGraphInstance: allowNativeGraphInstance) &&
                IsRedEyeIntroFormationActorCurrent(attempt) &&
                ReferenceEquals(state.LocalSourcePlayer, attempt.Source) &&
                ReferenceEquals(state.LocalPresentationPlayer,
                    attempt.Presentation);
        }

        private bool EnsureRedEyeIntroFormationNameTag(
            RedEyeIntroFormationState state)
        {
            RedEyeIntroFormationStartAttempt attempt = state?.StartAttempt;
            if (!IsRedEyeIntroFormationStateCurrent(state))
                return false;
            if (state.LocalNameTag != null)
                return true;

            GUIElements ui = GUIElements.me;
            var hud = ui?.hud;
            if (hud == null)
                return true;

            ulong steamId = attempt.LocalActor.SteamId;
            if (steamId == 0UL || !IsRedEyeIntroFormationStateCurrent(state))
                return false;

            string displayName = NameTagManager.GetSteamDisplayName(
                new CSteamID(steamId));
            if (!IsRedEyeIntroFormationStateCurrent(state))
                return false;
            if (state.LocalNameTag != null)
                return true;
            if (!ReferenceEquals(GUIElements.me, ui) ||
                !ReferenceEquals(ui.hud, hud))
            {
                return true;
            }

            GameObject candidate = NameTagManager.CreateNameTag(
                attempt.PresentationRoot,
                displayName,
                new CSteamID(steamId));
            if (candidate == null)
                return IsRedEyeIntroFormationStateCurrent(state);

            if (!IsRedEyeIntroFormationStateCurrent(state))
            {
                DestroyUnadoptedRedEyeIntroNameTag(candidate);
                return false;
            }
            if (!ReferenceEquals(GUIElements.me, ui) ||
                !ReferenceEquals(ui.hud, hud))
            {
                DestroyUnadoptedRedEyeIntroNameTag(candidate);
                return true;
            }
            if (state.LocalNameTag != null)
            {
                DestroyUnadoptedRedEyeIntroNameTag(candidate);
                return true;
            }

            PlayerNameTag tag = candidate.GetComponent<PlayerNameTag>();
            if (tag == null || tag.OwnerSteamID.m_SteamID != steamId ||
                tag.Target == null ||
                !tag.Target.IsChildOf(attempt.PresentationTransform))
            {
                DestroyUnadoptedRedEyeIntroNameTag(candidate);
                return true;
            }

            if (!IsRedEyeIntroFormationStateCurrent(state) ||
                state.LocalNameTag != null)
            {
                DestroyUnadoptedRedEyeIntroNameTag(candidate);
                return ReferenceEquals(redEyeIntroFormation, state) &&
                    state.LocalNameTag != null;
            }

            state.LocalNameTag = candidate;
            ApplyRedEyeIntroNameTagVisibility(state, steamId);
            return true;
        }

        private void ApplyRedEyeIntroNameTagVisibility(
            RedEyeIntroFormationState state,
            ulong steamId)
        {
            GameObject nameTag = state?.LocalNameTag;
            if (nameTag == null)
                return;

            bool suppressed = false;
            foreach (ulong owner in dialogueNameTagBubbleOwners.Values)
            {
                if (owner == steamId)
                {
                    suppressed = true;
                    break;
                }
            }

            WorldGameObject source = state.LocalSourcePlayer?.wgo;
            if (!suppressed && source != null && SpeechBubbleGUI.all != null &&
                SpeechBubbleGUI.all.TryGetValue(
                    source.unique_id, out SpeechBubbleGUI bubble) &&
                bubble != null)
            {
                suppressed = true;
            }

            if (nameTag.activeSelf == suppressed)
                nameTag.SetActive(!suppressed);
        }

        private void AbortStaleRedEyeIntroFormation(
            RedEyeIntroFormationState state)
        {
            if (state == null || !ReferenceEquals(redEyeIntroFormation, state))
                return;

            RedEyeIntroFormationStartAttempt attempt = state.StartAttempt;
            redEyeIntroFormation = null;
            if (ReleaseRedEyeIntroDialoguePresentation(state))
            {
                for (int i = 0; i < state.HiddenRenderers.Count; i++)
                {
                    Renderer renderer = state.HiddenRenderers[i].Key;
                    if (renderer != null)
                        renderer.enabled = state.HiddenRenderers[i].Value;
                }
            }

            if (state.LocalNameTag != null)
                DestroyUnadoptedRedEyeIntroNameTag(state.LocalNameTag);

            if (attempt != null && IsExactRedEyeProxyOwnedByAttempt(attempt) &&
                !IsRedEyeIntroPresentationAdopted(attempt))
            {
                try
                {
                    UnityEngine.Object.Destroy(attempt.PresentationRoot);
                }
                catch
                {
                    // Stale cleanup stays limited to the exact operation proxy.
                }
            }
        }

        private void DestroyUnadoptedRedEyeIntroNameTag(GameObject nameTag)
        {
            if (nameTag == null || IsRedEyeIntroNameTagAdopted(nameTag))
                return;
            try
            {
                NameTagManager.DestroyNameTag(nameTag);
            }
            catch
            {
                if (!IsRedEyeIntroNameTagAdopted(nameTag))
                    UnityEngine.Object.Destroy(nameTag);
            }
        }

        private bool IsRedEyeIntroNameTagAdopted(GameObject nameTag)
        {
            OnlineCoopManager currentManager = Instance;
            return IsRedEyeIntroNameTagAdoptedByManager(this, nameTag) ||
                (!ReferenceEquals(currentManager, this) &&
                 IsRedEyeIntroNameTagAdoptedByManager(
                    currentManager, nameTag));
        }

        private static bool IsRedEyeIntroNameTagAdoptedByManager(
            OnlineCoopManager manager,
            GameObject nameTag,
            Transform dialogueAnchor = null,
            RedEyeIntroFormationState closingState = null)
        {
            bool hasNameTag = !ReferenceEquals(nameTag, null);
            bool hasDialogueAnchor = !ReferenceEquals(dialogueAnchor, null);
            if (manager == null || !hasNameTag && !hasDialogueAnchor)
                return false;

            RedEyeIntroFormationState formation =
                manager.redEyeIntroFormation;
            if (hasNameTag &&
                ReferenceEquals(formation?.LocalNameTag, nameTag))
                return true;

            if (formation != null && !ReferenceEquals(formation, closingState))
            {
                for (int i = 0; i < formation.RemoteNameTagLeases.Count; i++)
                {
                    RedEyeRemoteNameTagLease lease =
                        formation.RemoteNameTagLeases[i];
                    if (hasNameTag &&
                        ReferenceEquals(lease.NameTagObject, nameTag) ||
                        hasDialogueAnchor &&
                        ReferenceEquals(lease.DialogueAnchor, dialogueAnchor))
                        return true;
                }

                if (hasDialogueAnchor)
                {
                    GameObject localNameTag = formation.LocalNameTag;
                    if (localNameTag != null)
                    {
                        PlayerNameTag localTag =
                            localNameTag.GetComponent<PlayerNameTag>();
                        if (localTag != null &&
                            ReferenceEquals(localTag.Target, dialogueAnchor))
                            return true;
                    }
                    foreach (Transform anchor in formation.DialogueAnchors.Values)
                        if (ReferenceEquals(anchor, dialogueAnchor))
                            return true;
                }
            }

            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> held =
                manager.remotePeerRecords?.SnapshotOrdered();
            if (held == null)
                return false;
            for (int i = 0; i < held.Count; i++)
            {
                GameObject candidate = held[i].Record?.NameTag;
                if (hasNameTag && ReferenceEquals(candidate, nameTag))
                    return true;
                if (hasDialogueAnchor && candidate != null)
                {
                    PlayerNameTag candidateTag =
                        candidate.GetComponent<PlayerNameTag>();
                    if (candidateTag != null &&
                        ReferenceEquals(candidateTag.Target, dialogueAnchor))
                        return true;
                }
            }
            return false;
        }

        private void AbortRedEyeIntroFormationStart(
            RedEyeIntroFormationStartAttempt attempt)
        {
            if (attempt == null)
                return;

            if (attempt.State != null)
            {
                // EndRedEyeIntroFormation or a successor owns all state that
                // was published. Never restore its anchors or visuals here.
                if (!ReferenceEquals(redEyeIntroFormation, attempt.State))
                    return;

                bool restoreSourceVisuals =
                    IsRedEyeIntroFormationStartCurrent(attempt);
                redEyeIntroFormation = null;
                if (restoreSourceVisuals)
                {
                    for (int i = 0;
                         i < attempt.State.HiddenRenderers.Count; i++)
                    {
                        Renderer renderer = attempt.State.HiddenRenderers[i].Key;
                        if (renderer != null)
                            renderer.enabled =
                                attempt.State.HiddenRenderers[i].Value;
                    }
                }
            }
            else if (redEyeIntroFormation?.LocalPresentationPlayer ==
                         attempt.Presentation ||
                     (attempt.NameTag != null &&
                      redEyeIntroFormation?.LocalNameTag == attempt.NameTag))
            {
                return;
            }

            if (attempt.NameTag != null &&
                redEyeIntroFormation?.LocalNameTag != attempt.NameTag)
            {
                try
                {
                    NameTagManager.DestroyNameTag(attempt.NameTag);
                }
                catch
                {
                    // Continue to remove the exact operation-owned proxy.
                }
            }

            if (IsExactRedEyeProxyOwnedByAttempt(attempt) &&
                !IsRedEyeIntroPresentationAdopted(attempt) &&
                redEyeIntroFormation?.LocalPresentationPlayer !=
                    attempt.Presentation)
            {
                try
                {
                    UnityEngine.Object.Destroy(attempt.PresentationRoot);
                }
                catch
                {
                    // A failed Unity destroy must not broaden cleanup targets.
                }
            }
        }

        private bool IsExactRedEyeProxyOwnedByAttempt(
            RedEyeIntroFormationStartAttempt attempt)
        {
            return attempt?.Presentation != null &&
                attempt.PresentationRoot != null &&
                attempt.PresentationTransform != null &&
                !ReferenceEquals(attempt.Presentation, attempt.Source) &&
                !ReferenceEquals(attempt.PresentationRoot, attempt.SourceRoot) &&
                !ReferenceEquals(attempt.PresentationTransform,
                    attempt.SourceTransform) &&
                !attempt.Presentation.is_local_player &&
                ReferenceEquals(attempt.Presentation.gameObject,
                    attempt.PresentationRoot) &&
                ReferenceEquals(attempt.Presentation.transform,
                    attempt.PresentationTransform);
        }

        private bool IsRedEyeIntroPresentationAdopted(
            RedEyeIntroFormationStartAttempt attempt)
        {
            if (attempt?.Presentation == null)
                return false;

            OnlineCoopManager currentManager = Instance;
            return IsRedEyeIntroPresentationAdoptedByManager(this, attempt) ||
                (!ReferenceEquals(currentManager, this) &&
                 IsRedEyeIntroPresentationAdoptedByManager(
                     currentManager, attempt));
        }

        private static bool IsRedEyeIntroPresentationAdoptedByManager(
            OnlineCoopManager manager,
            RedEyeIntroFormationStartAttempt attempt)
        {
            if (manager == null || attempt == null ||
                attempt.Presentation == null)
                return false;

            WorldGameObject currentPlayer = MainGame.me != null
                ? MainGame.me.player
                : null;
            if (attempt.Presentation.is_local_player ||
                IsRedEyePresentationAvatar(manager.localPlayer, attempt) ||
                (attempt.PresentationRoot != null && currentPlayer != null &&
                 ReferenceEquals(currentPlayer.gameObject,
                     attempt.PresentationRoot)) ||
                ReferenceEquals(
                    manager.redEyeIntroFormation?.LocalPresentationPlayer,
                    attempt.Presentation))
            {
                return true;
            }

            return manager.HasHeldRemotePresentationAvatar(attempt);
        }

        private static bool IsRedEyePresentationAvatar(
            PlayerComponent player,
            RedEyeIntroFormationStartAttempt attempt)
        {
            return ReferenceEquals(player, attempt.Presentation) ||
                (player != null &&
                 (ReferenceEquals(player.gameObject, attempt.PresentationRoot) ||
                  ReferenceEquals(player.transform,
                      attempt.PresentationTransform)));
        }
    }
}
