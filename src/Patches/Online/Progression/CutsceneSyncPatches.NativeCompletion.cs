using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Patches
{
    static partial class CutsceneSyncPatches
    {
        // Generic cinematics are discovered after the graph has been created;
        // they never passed through WrapCutsceneFinishedCallback. Bind their
        // deferred promotion to the actual returned engine, not its script name.
        // Weak keys avoid retaining every non-cinematic utility graph observed
        // by the generic creation prefixes until a session ends.
        private static readonly ConditionalWeakTable<CustomFlowScript, NativeFlowScriptLifetime>
            nativeFlowLifetimes = new ConditionalWeakTable<CustomFlowScript, NativeFlowScriptLifetime>();
        private static object nativeFlowSessionCycle = new object();

        internal static void ResetNativeFlowSession()
        {
            nativeFlowSessionCycle = new object();
            LocalNativeFlowUiToken[] tokens =
                SnapshotLocalNativeFlowUiTokens().ToArray();
            foreach (LocalNativeFlowUiToken token in tokens)
                RemoveLocalNativeFlowUiToken(token);
        }

        internal static NativeFlowScriptLifetime
            CreateNativeFlowScriptLifetime()
        {
            var lifetime = new NativeFlowScriptLifetime
            {
                LocalActor = TryCaptureLocalCompletionActor()
            };
            if (!TryCaptureRemoteCutsceneWorld(
                    out lifetime.WorldNamespace,
                    out lifetime.WorldGeneration))
            {
                lifetime.WorldNamespace = null;
                lifetime.WorldGeneration = 0UL;
            }
            return lifetime;
        }

        internal sealed class NativeFlowScriptLifetime
        {
            internal readonly object SessionCycle = nativeFlowSessionCycle;
            internal CustomFlowScript Source;
            internal LocalSyncedCutscene Promoted;
            internal CharacterActorContext LocalActor;
            internal object WorldNamespace;
            internal ulong WorldGeneration;
            internal readonly List<LocalNativeFlowUiToken>
                LocalNativeFlowUiTokens = new List<LocalNativeFlowUiToken>();
            internal bool EngineFinished, CompletionDispatched;
            // The lobby-host scene this host's own run recorded in the run ledger, ended at native completion.
            internal string HostLedgerScene = null;
            // d-cov3c: the open-route lobby-host scene this guest's copy runs; its open-start token ends with the copy.
            internal string OpenStartScene = null;
            internal byte[] OpenStartTokenNonce = null;
            // The exact object-graph token minted for this native attach instance, when it was announced.
            internal long ObjectGraphUniqueId;
            internal byte[] ObjectGraphStartTokenNonce = null;
            internal bool FinishCallbackObserved;
            internal bool RemoteStartInProgress;
            internal string FinishedScriptName;
            internal bool CleanupOnlyLateBinding;
        }

        [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript))]
        [HarmonyPostfix]
        public static void RunFlowScript_NativeLifetimePostfix(object __state, CustomFlowScript __result) =>
            BindCreatedNativeFlow(__state as NativeFlowScriptLifetime, __result);

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.AttachFlowScript))]
        [HarmonyPostfix]
        public static void AttachFlowScript_NativeLifetimePostfix(object __state, CustomFlowScript __result) =>
            BindCreatedNativeFlow(__state as NativeFlowScriptLifetime, __result);

        internal static void BindCreatedNativeFlow(NativeFlowScriptLifetime lifetime, CustomFlowScript source)
        {
            if (lifetime == null || source == null || !ReferenceEquals(lifetime.SessionCycle, nativeFlowSessionCycle) ||
                !ReferenceEquals(lifetime.Source, null) || lifetime.EngineFinished ||
                nativeFlowLifetimes.TryGetValue(source, out _)) return;
            lifetime.Source = source;
            nativeFlowLifetimes.Add(source, lifetime);
            if (lifetime.ObjectGraphUniqueId > 0L && lifetime.ObjectGraphStartTokenNonce != null)
                SceneObjectGraphCopyPatches.Bind(source, lifetime.ObjectGraphUniqueId, lifetime.ObjectGraphStartTokenNonce);
            if (lifetime.Promoted != null)
            {
                lifetime.Promoted.NativeEngine = source;
                foreach (LocalNativeFlowUiToken token in
                    lifetime.LocalNativeFlowUiTokens)
                {
                    if (token != null && !token.Retired &&
                        !lifetime.Promoted.LocalNativeFlowUiTokens.Contains(token))
                        lifetime.Promoted.LocalNativeFlowUiTokens.Add(token);
                }
            }
            DispatchNativeFlowCompletion(lifetime);
        }

        /// <summary>
        /// Binds the exact engine returned by a remote mirror start even if
        /// Disable/reset ran reentrantly while GS.RunFlowScript was executing.
        /// This path creates no new authority: it only attaches the engine to
        /// the already-promoted exact record so a later definite native finish
        /// can retire its guard and lease.
        /// </summary>
        internal static bool BindReturnedMirroredNativeFlowForCleanup(
            NativeFlowScriptLifetime lifetime,
            LocalSyncedCutscene promoted,
            CustomFlowScript source)
        {
            if (lifetime == null || promoted == null || source == null ||
                !ReferenceEquals(lifetime.Promoted, promoted) ||
                !promoted.MirrorsRemoteExecution ||
                (!ReferenceEquals(lifetime.Source, null) &&
                 !ReferenceEquals(lifetime.Source, source)) ||
                (!ReferenceEquals(promoted.NativeEngine, null) &&
                 !ReferenceEquals(promoted.NativeEngine, source)))
            {
                return false;
            }

            if (nativeFlowLifetimes.TryGetValue(
                    source,
                    out NativeFlowScriptLifetime existing) &&
                !ReferenceEquals(existing, lifetime))
            {
                return false;
            }

            lifetime.Source = source;
            promoted.NativeEngine = source;
            if (!nativeFlowLifetimes.TryGetValue(source, out existing))
                nativeFlowLifetimes.Add(source, lifetime);

            lifetime.CleanupOnlyLateBinding =
                !ReferenceEquals(
                    lifetime.SessionCycle,
                    nativeFlowSessionCycle) ||
                !localSyncedCutscenes.Contains(promoted) ||
                !IsNativeFlowLifetimeCurrent(lifetime);

            foreach (LocalNativeFlowUiToken token in
                lifetime.LocalNativeFlowUiTokens)
            {
                if (token != null && !token.Retired &&
                    !promoted.LocalNativeFlowUiTokens.Contains(token))
                {
                    promoted.LocalNativeFlowUiTokens.Add(token);
                }
            }

            return true;
        }

        internal static bool BindPromotedNativeFlow(NativeFlowScriptLifetime lifetime, LocalSyncedCutscene promoted)
        {
            if (lifetime == null || promoted == null || lifetime.Promoted != null ||
                !ReferenceEquals(lifetime.SessionCycle, nativeFlowSessionCycle) ||
                !IsNativeFlowLifetimeCurrent(lifetime) ||
                (promoted.LocalCompletionActor != null &&
                 (lifetime.LocalActor == null ||
                  !promoted.LocalCompletionActor
                      .IsSameCurrentAdmissionAs(lifetime.LocalActor))) ||
                (promoted.WorldNamespace != null &&
                 (!ReferenceEquals(
                      promoted.WorldNamespace,
                      lifetime.WorldNamespace) ||
                  promoted.WorldGeneration != lifetime.WorldGeneration)))
            {
                return false;
            }

            lifetime.Promoted = promoted;
            if (lifetime.Source != null)
            {
                promoted.NativeEngine = lifetime.Source;
                if (lifetime.LocalActor != null &&
                    (promoted.LocalCompletionActor == null ||
                     !promoted.LocalCompletionActor
                         .IsSameCurrentAdmissionAs(lifetime.LocalActor)))
                {
                    promoted.LocalCompletionActor = lifetime.LocalActor;
                }
                if (lifetime.WorldNamespace != null &&
                    lifetime.WorldGeneration != 0UL)
                {
                    promoted.WorldNamespace = lifetime.WorldNamespace;
                    promoted.WorldGeneration = lifetime.WorldGeneration;
                }
                foreach (LocalNativeFlowUiToken token in
                    lifetime.LocalNativeFlowUiTokens)
                {
                    if (token != null && !token.Retired &&
                        !promoted.LocalNativeFlowUiTokens.Contains(token))
                        promoted.LocalNativeFlowUiTokens.Add(token);
                }
            }
            // A callback during announcement may have finished the exact source
            // before BroadcastSyncAndWalk returned its new local record.
            DispatchNativeFlowCompletion(lifetime);
            return true;
        }

        private static bool CanPromoteNativeFlow(
            NativeFlowScriptLifetime lifetime) =>
            lifetime == null ||
            (ReferenceEquals(
                 lifetime.SessionCycle,
                 nativeFlowSessionCycle) &&
             lifetime.Source != null && !lifetime.EngineFinished &&
             lifetime.Promoted == null &&
             IsNativeFlowLifetimeCurrent(lifetime));

        internal static bool TryRunNativeFlowPromotion(
            NativeFlowScriptLifetime lifetime,
            Action promotion)
        {
            if (promotion == null || !CanPromoteNativeFlow(lifetime))
                return false;

            promotion();
            return true;
        }

        internal static bool IsNativeFlowLifetimeCurrent(
            NativeFlowScriptLifetime lifetime)
        {
            if (lifetime == null)
                return true;

            if (lifetime.LocalActor == null ||
                lifetime.WorldNamespace == null ||
                lifetime.WorldGeneration == 0UL ||
                !ReferenceEquals(
                    lifetime.SessionCycle,
                    nativeFlowSessionCycle) ||
                !IsRemoteCutsceneWorldCurrent(
                    lifetime.WorldNamespace,
                    lifetime.WorldGeneration))
            {
                return false;
            }

            CharacterActorContext currentLocalActor =
                TryCaptureLocalCompletionActor();
            return currentLocalActor != null &&
                   lifetime.LocalActor.IsSameCurrentAdmissionAs(
                       currentLocalActor) &&
                   IsRemoteCutsceneWorldCurrent(
                       lifetime.WorldNamespace,
                       lifetime.WorldGeneration);
        }

        /// <summary>
        /// Whether this exact native script instance is still running under the local actor and world generation
        /// captured when GS.RunFlowScript started it. Consumers of delayed native graph nodes use this to retain the
        /// initiating actor across latent dialogue and tutorial waits.
        /// </summary>
        internal static bool IsNativeFlowSourceLifetimeCurrent(
            CustomFlowScript source)
        {
            return !ReferenceEquals(source, null) &&
                   nativeFlowLifetimes.TryGetValue(
                       source,
                       out NativeFlowScriptLifetime lifetime) &&
                   ReferenceEquals(lifetime.Source, source) &&
                   !lifetime.EngineFinished &&
                   IsNativeFlowLifetimeCurrent(lifetime);
        }

        [HarmonyPatch(typeof(CustomFlowScript), nameof(CustomFlowScript.TerminateMe))]
        [HarmonyPostfix]
        public static void CustomFlowScript_NativeCompletionPostfix(CustomFlowScript __instance)
        {
            // A graph that ends ends the environment holds it opened (slice d-cov5w), whatever its completion evidence.
            if (!ReferenceEquals(__instance, null))
                GraveyardKeeperCoop.Multiplayer.EnvironmentHold.ReleaseOwner(__instance.script_name);
            // The pray graph ends: the starter takes its sermon token and tells the host to end its pray copy under the press
            // nonce (P2EH-S2); the fallback close keeps the token from staying live for the bishop week when nothing was sent.
            if (!ReferenceEquals(__instance, null) &&
                string.Equals(__instance.script_name, Multiplayer.SceneWriteGuestTokens.SermonScene, StringComparison.Ordinal))
            {
                Multiplayer.SceneStartSend.TryReleaseSermonCopy();
                Multiplayer.SceneWriteGuestLive.CloseSermon();
            }
            // TerminateMe pauses and detaches the graph before destroying its
            // object and invoking the original callback. Its normal return is
            // native completion evidence; returning player control alone is not.
            if (ReferenceEquals(__instance, null) ||
                !nativeFlowLifetimes.TryGetValue(__instance, out var lifetime) ||
                !ReferenceEquals(lifetime.Source, __instance)) return;
            nativeFlowLifetimes.Remove(__instance);
            lifetime.EngineFinished = true;
            NoteHostOwnLobbyHostRunEnded(lifetime.HostLedgerScene);
            if (!string.IsNullOrEmpty(lifetime.OpenStartScene) && lifetime.OpenStartTokenNonce != null)
                Multiplayer.SceneStartSend.TryReleaseOpenStart(lifetime.OpenStartScene, lifetime.OpenStartTokenNonce);
            LocalNativeFlowUiToken[] tokens =
                lifetime.LocalNativeFlowUiTokens.ToArray();
            foreach (LocalNativeFlowUiToken token in tokens)
                RemoveLocalNativeFlowUiToken(token);
            DispatchNativeFlowCompletion(lifetime);
        }

        private static void DispatchNativeFlowCompletion(NativeFlowScriptLifetime lifetime)
        {
            var local = lifetime.Promoted;
            if (!lifetime.EngineFinished || lifetime.CompletionDispatched || local == null) return;
            lifetime.CompletionDispatched = true;
            try
            {
                RemoteCutscenePresentationHooks hooks =
                    CreateRemoteCutscenePresentationHooks();
                bool currentLifetime = ReferenceEquals(
                    lifetime.SessionCycle,
                    nativeFlowSessionCycle);
                bool registeredLocal = localSyncedCutscenes.Contains(local);

                // A definitive native finish must always release the exact
                // mirror's engine protection, even when Disable/reset has
                // invalidated its session cycle. In that stale-cycle case,
                // retire bookkeeping/resources only; never replay local or
                // remote gameplay completion effects.
                if (local.MirrorsRemoteExecution)
                {
                    if (!ReferenceEquals(local.NativeEngine, lifetime.Source))
                        return;

                    if (!currentLifetime || !registeredLocal)
                    {
                        RetireDefinitelyEndedMirroredEngine(
                            local,
                            hooks,
                            allowDialogueEffect: false);
                        return;
                    }

                    MirroredFlowScriptCompletionDisposition disposition =
                        DispatchPromotedNativeFlowFinished(
                            local,
                            lifetime.FinishedScriptName ??
                                local.ScriptName,
                            hooks);
                    if (disposition ==
                        MirroredFlowScriptCompletionDisposition
                            .DeferredForActorScope)
                    {
                        hooks.RequestPostScopeCompletionDrain?.Invoke();
                    }

                    return;
                }

                if (currentLifetime && registeredLocal)
                {
                    MirroredFlowScriptCompletionDisposition disposition =
                        DispatchPromotedNativeFlowFinished(
                            local,
                            lifetime.FinishedScriptName ??
                                local.ScriptName,
                            hooks);
                    if (disposition ==
                        MirroredFlowScriptCompletionDisposition
                            .DeferredForActorScope)
                    {
                        hooks.RequestPostScopeCompletionDrain?.Invoke();
                    }
                }
                else if (registeredLocal)
                {
                    // The engine ended after its owning world/session was
                    // retired. Drop only stale local bookkeeping; do not run
                    // the callback/grant path in a replacement session.
                    RetireStaleLocalEngine(local, hooks);
                }
            }
            catch (Exception ex)
            {
                // Keep existing actor-bound protection fail-closed on unexpected
                // cleanup failures; never replay a native completion callback.
                CoopMod.Logger.LogWarning("[CutsceneSync] Generic FlowScript engine completion cleanup failed: " + ex.Message);
            }
        }
    }
}
