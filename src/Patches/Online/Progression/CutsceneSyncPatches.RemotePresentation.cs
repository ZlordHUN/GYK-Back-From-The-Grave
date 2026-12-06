using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CutsceneSyncPatches
    {
        internal enum RemoteFlowStartDisposition : byte
        {
            NotStarted = 0,
            Started = 1,
            Indeterminate = 2
        }

        internal sealed class RemoteFlowScriptStartResult
        {
            internal RemoteFlowScriptStartResult(
                RemoteFlowStartDisposition disposition,
                CustomFlowScript engine)
            {
                Disposition = disposition;
                Engine = engine;
            }

            internal RemoteFlowStartDisposition Disposition { get; }
            internal CustomFlowScript Engine { get; }
        }

        internal enum MirroredFlowScriptCompletionDisposition : byte
        {
            Ignored = 0,
            DeferredForActorScope = 1,
            Completed = 2,
            RetiredAfterWorldChange = 3,
            RetiredAfterActorAdmissionEnded = 4
        }

        internal delegate bool GerryCampaignSideEffectsAuthorizer(
            RemoteCutsceneSession session,
            out string rejectionCode);

        /// <summary>
        /// Explicit effect boundary for the production receiver/presentation
        /// orchestration. Admission, selection, exact engine identity and
        /// authority stay in CutsceneSyncPatches; only native/UI effects enter
        /// through these delegates.
        /// </summary>
        internal sealed class RemoteCutscenePresentationHooks
        {
            internal Func<RemoteCutsceneSession, bool>
                HasExternalProtectedPresentation { get; set; }
            internal Func<RemoteCutsceneSession, bool>
                IsGerryCampaignSession;
            internal GerryCampaignSideEffectsAuthorizer
                TryAuthorizeGerryCampaignSideEffects;
            internal Action<RemoteCutsceneSession>
                ApplyGerryCampaignSideEffects;
            internal Action<string>
                LogGerryCampaignSideEffectRejection;
            internal Func<IReadOnlyCollection<object>>
                GetVisibleLocalDialogueWidgets;
            internal Func<bool> HasIndependentLocalNpcVisualAuthority;
            internal Action<RemoteCutsceneSession> PrepareActivation;
            internal Action<RemoteCutsceneSession> ApplyActivationEffects;
            internal Action<RemoteCutsceneSession> EnsureSharedDialogueOwner;
            // A participant of a live observed scene: the sender who runs the
            // scene owns its dialogue, so the participant's clicks reach it.
            internal Action<RemoteCutsceneSession> EnsureObservedDialogueOwner;
            internal Action<CharacterActorContext, object> ReleaseObservedDialogue;
            internal Func<CharacterActorContext, object> CaptureDialogueOrigin;
            internal Func<CharacterActorContext, string, bool,
                ObservedControlLease> AcquireControlLease;
            internal Action<ObservedControlLease, LocalSyncedCutscene>
                ReleaseControlLease;
            internal Func<ObservedControlLeaseReleaseHooks>
                GetControlLeaseReleaseHooks;
            internal Func<string, LocalSyncedCutscene,
                NativeFlowScriptLifetime,
                CustomFlowScript.OnFinishedDelegate,
                RemoteFlowScriptStartResult> RunFlowScript;
            internal Func<RemoteCutsceneSession, Vector3?>
                GetRemotePlayerPosition;
            internal Func<Vector3?> GetFreshMirrorLocalPosition;
            internal Func<string> GetFreshMirrorLocalZoneId;
            internal Func<CharacterActorContext, bool>
                IsLocalCompletionActorCurrent;
            internal Func<bool> AreLocalCutsceneActorsMoving;
            internal Func<Vector3, bool> IsWithinParticipationScope;
            internal Func<RemoteCutsceneSession, ObservedMovementPresentation>
                BeginObservedMovement;
            internal Func<ObservedMovementPresentation, RemoteCutsceneSession,
                Vector3, byte, bool> StartObservedJoinWalk;
            internal Action<RemoteCutsceneSession> ApplyRemoteCamera;
            internal Action<ObservedMovementPresentation, string>
                EndObservedMovement;
            internal Action<RemoteCutsceneSession, string> RestoreRemoteCamera;
            internal Action<LocalSyncedCutscene> NotifyDialogueOriginFinished;
            internal Action<RemoteCutsceneSession> ApplyParticipantFacing;
            internal Action<LocalSyncedCutscene> ApplyLocalCompletionFacing;
            internal Action<string> EnsureLocalPersonalItemGrantAllocation;
            internal Action<LocalSyncedCutscene> SendLocalCutsceneComplete;
            internal Action<string> LogLocalCompletion;
            internal Action RequestPostScopeCompletionDrain;
            internal Func<string, bool> RequiresLocalFlowScriptMirror;
            internal Action<RemoteCutsceneSession,
                RetainedCutsceneSessionRecord> RememberCompletedPresentation;
            internal Action<RemoteCutsceneSession,
                RetainedCutsceneSessionRecord> ApplyCompletionEffects;
            internal Action<Exception> ReportFailure;
        }

        /// <summary>
        /// Exact local/native presentation state shared by the Harmony runtime
        /// and the linked retained-cutscene lifecycle tests. This is the
        /// shipping state object, not a test projection.
        /// </summary>
        internal sealed class LocalSyncedCutscene
        {
            public string ScriptName;
            public Vector3 OriginWorldPos;
            public string OriginZoneId;
            // The number this machine sent with the start of this run (frame 70); its finish (frame 76)
            // carries the same number. Zero for a mirrored run, which never broadcasts a finish.
            public uint RunId;
            public float StartedAt;
            public bool CompletionSent;
            public bool MirrorsRemoteExecution;
            public bool SuppressCompletionBroadcast;
            public float CompletionRequestedAt;
            public float CompletionSettledAt;
            public string CompletionReason;
            public bool VisualTailActive;
            public CharacterActorContext RemoteActor;
            public RemoteCutsceneSession RemoteSession;
            public object WorldNamespace;
            public ulong WorldGeneration;
            public MirroredCutsceneDialogueLifetime MirroredDialogueLifetime;
            public bool RemoteExecutionProtectionActive;
            public bool RemoteExecutionFinished;
            public bool PendingRemoteEngineCompletion;
            public bool PendingRemoteEngineCompletionPostScopeRetry;
            public string PendingRemoteEngineCompletionScriptName;
            public int PendingRemoteEngineCompletionAttempts;
            public float PendingRemoteEngineCompletionStartedAt;
            public bool PendingRemoteEngineTerminalCleanup;
            public ObservedControlLease RemoteExecutionControlLease;
            // A presentation/session teardown may release this lease before
            // the native engine is known to have ended. Keep only a one-shot
            // cleanup receipt so definitive completion can restore the same
            // local target if it is still current; this is not active custody.
            public ObservedControlLease DeferredControlRestoreLease;
            public bool DeferredControlRestoreConsumed;
            public bool PresentationAborted;
            public bool MirroredCompletionNotified;
            public CustomFlowScript.OnFinishedDelegate
                PendingLocalCompletionCallback;
            public string PendingLocalCompletionScriptName;
            public int PendingLocalCompletionAttempts;
            public float PendingLocalCompletionStartedAt;
            public bool PendingLocalCompletionTerminalDrop;
            public bool PendingLocalCompletionIsPresentationOnly;
            public CharacterActorContext LocalCompletionActor;
            public bool LocalEngineCompletionCallbackConsumed;
            public CustomFlowScript NativeEngine;
            public readonly List<LocalNativeFlowUiToken>
                LocalNativeFlowUiTokens = new List<LocalNativeFlowUiToken>();
        }

        /// <summary>
        /// Exact local GUI lifetime tied to the native FlowScript that produced
        /// it. This is deliberately distinct from the retained DialogueSync
        /// origin captured for a remote mirror. A raw native receipt can become
        /// current again if its closure/port references are restored, but a
        /// retired GUI token is never resurrected; only a new ShowMessage or
        /// ShowAnswers invocation may issue a replacement token.
        /// </summary>
        internal sealed class LocalNativeFlowUiToken
        {
            internal object Widget;
            internal object Receipt;
            internal Func<bool> IsReceiptCurrent;
            internal Func<bool> IsWidgetCurrent;
            internal CustomFlowScript Source;
            internal NativeFlowScriptLifetime Lifetime;
            internal CharacterActorContext Actor;
            internal object WorldNamespace;
            internal ulong WorldGeneration;
            internal bool Retired;
        }

        /// <summary>
        /// Exact GUI producer invocation. A later/reentrant invocation may
        /// supersede the widget before this one returns; the older postfix
        /// must never replace that successor's token.
        /// </summary>
        internal sealed class LocalNativeFlowUiInvocation
        {
            internal string ProducerKey;
            internal long Revision;
            internal object Widget;
            internal Delegate Continuation;
            internal LocalNativeFlowUiToken PriorToken;
        }

        /// <summary>
        /// Native reads for one local-flow UI binding. The adapter supplies
        /// live values; this shared shipping predicate owns the exact identity
        /// and liveness policy and is also exercised by the linked harness.
        /// </summary>
        internal sealed class LocalNativeFlowUiBindingEvidence
        {
            internal object Widget;
            internal object CurrentWidget;
            internal bool WidgetVisible;
            internal bool WidgetActive;
            internal Delegate Continuation;
            internal Delegate ReceiptContinuation;
            internal Delegate CurrentWidgetContinuation;
            internal object Source;
            internal object RegisteredSource;
            internal object CurrentSourceComponent;
            internal object Graph;
            internal object ReceiptGraph;
            internal object Controller;
            internal object ReceiptController;
            internal object CurrentGraphAgent;
            internal object CurrentControllerGraph;
            internal object SourceGameObject;
            internal object ControllerGameObject;
            internal object ReceiptSourceWorldGameObject;
            internal object SourceTransformParent;
            internal object CurrentSourceTransformParent;
            internal bool SourceEnabled;
            internal bool SourceStarted;
            internal bool SourceActive;
            internal bool ControllerEnabled;
            internal bool ControllerActive;
            internal bool GraphRunning;
            internal bool GraphPaused;
            internal Func<bool> ReceiptIsCurrent;
        }

        /// <summary>
        /// Narrow live-read boundary for the shared local UI binding mapper.
        /// Native callers provide reads, while the shipping method below
        /// assembles and checks the identity graph on every use.
        /// </summary>
        internal sealed class LocalNativeFlowUiBindingReads
        {
            internal object Widget;
            internal Func<object> ReadCurrentWidget;
            internal Func<bool> ReadWidgetVisible;
            internal Func<bool> ReadWidgetActive;
            internal Delegate Continuation;
            internal Func<Delegate> ReadReceiptContinuation;
            internal Func<Delegate> ReadCurrentWidgetContinuation;
            internal object Source;
            internal Func<object> ReadRegisteredSource;
            internal Func<object> ReadCurrentSourceComponent;
            internal object Graph;
            internal Func<object> ReadReceiptGraph;
            internal object Controller;
            internal Func<object> ReadReceiptController;
            internal Func<object> ReadCurrentGraphAgent;
            internal Func<object> ReadCurrentControllerGraph;
            internal object SourceGameObject;
            internal Func<object> ReadControllerGameObject;
            internal Func<object> ReadReceiptSourceWorldGameObject;
            internal object SourceTransformParent;
            internal Func<object> ReadCurrentSourceTransformParent;
            internal Func<bool> ReadSourceEnabled;
            internal Func<bool> ReadSourceStarted;
            internal Func<bool> ReadSourceActive;
            internal Func<bool> ReadControllerEnabled;
            internal Func<bool> ReadControllerActive;
            internal Func<bool> ReadGraphRunning;
            internal Func<bool> ReadGraphPaused;
            internal Func<bool> ReadReceiptIsCurrent;
        }

        /// <summary>
        /// A completed selected remote presentation may retain only its own
        /// actor/world visual lane until actor movement settles.
        /// </summary>
        internal sealed class RemoteNpcVisualTail
        {
            public CSteamID SenderID;
            public RemoteCutsceneSession Session;
            public CharacterActorContext Actor;
            public object WorldNamespace;
            public ulong WorldGeneration;
            public float StartedAt;
        }

        internal sealed class ObservedControlLease
        {
            internal ObservedControlLease(
                CharacterActorContext ownerActor,
                bool requiresLetterbox)
            {
                OwnerActor = ownerActor;
                RequiresLetterbox = requiresLetterbox;
            }

            internal CharacterActorContext OwnerActor { get; }
            internal bool RequiresLetterbox { get; }
            internal CharacterActorContext LocalActor;
            internal object LocalControlTarget;
            internal object WorldNamespace;
            internal ulong WorldGeneration;
            internal bool IsReleased { get; private set; }

            internal void MarkReleased()
            {
                IsReleased = true;
            }
        }

        internal sealed class ObservedControlLeaseReleaseHooks
        {
            internal Func<CharacterActorContext, bool> IsLocalActorCurrent;
            internal Func<object, bool> IsLocalControlTargetCurrent;
            internal Func<object, ulong, bool> IsWorldCurrent;
            internal Func<bool> HasIndependentLocalNpcVisualAuthority;
            internal Func<IReadOnlyCollection<object>>
                GetVisibleLocalDialogueWidgets;
            internal Action<ObservedControlLease, bool>
                KeepLocalPlayerLocked;
            internal Action<ObservedControlLease, LocalSyncedCutscene>
                RestoreLocalPlayerControls;
            internal Action OnNoLeases;
            // The last lease was released while another presentation still
            // had custody, so the controls were not given back.
            internal Action<ObservedControlLease> OnRestoreDeferred;
            internal Action<Exception> ReportFailure;
        }

        /// <summary>
        /// Granular native effects used when the final observed-control lease
        /// is released. The shared shipping adapter rechecks exact target,
        /// world and successor custody before each effect.
        /// </summary>
        internal sealed class ObservedControlRestoreEffects
        {
            internal Action StopMovement;
            internal Action ClearPath;
            internal Action RestoreCharacterControl;
            internal Action EnableLocalPlayer;
        }

        private static RemoteNpcVisualTail remoteNpcVisualTail;
        private static readonly List<LocalSyncedCutscene> localSyncedCutscenes =
            new List<LocalSyncedCutscene>();
        private const int MAX_OBSERVED_CONTROL_OWNERS = 16;
        private static readonly List<ObservedControlLease>
            observedControlLeases = new List<ObservedControlLease>();
        private static readonly List<LocalNativeFlowUiToken>
            localNativeFlowUiTokens = new List<LocalNativeFlowUiToken>();
        private static long localNativeFlowUiInvocationRevision;
        private static readonly Dictionary<string, long>
            localNativeFlowUiLatestInvocationByProducer =
                new Dictionary<string, long>(StringComparer.Ordinal);
        private const float RemotePresentationSessionTimeoutSeconds = 180f;
        private const float RemotePresentationTailTimeoutSeconds = 12f;
        private const int MAX_REMOTE_ENGINE_COMPLETION_RETRIES = 8;
        private const float REMOTE_ENGINE_COMPLETION_RETRY_SECONDS = 2f;
        private const int MAX_LOCAL_COMPLETION_CALLBACK_RETRIES = 8;
        private const float LOCAL_COMPLETION_CALLBACK_RETRY_SECONDS = 2f;

        internal static bool HasLocalObservedControlLease =>
            observedControlLeases.Count != 0;

        internal static bool HasActiveDebugTeleportConflict =>
            observerCameraLeaseOwner.HasActiveLease ||
            observedControlLeases.Count != 0 ||
            isGerryDigUpCutsceneActive || cinematicPresentationCallDepth > 0 ||
            localSyncedCutscenes.Count != 0;

        internal static bool HasCurrentLocalObservedControlLease(
            ObservedControlLeaseReleaseHooks hooks) =>
                FindCurrentObservedControlLease(hooks) != null;

        internal static bool TryRegisterObservedControlLease(
            ObservedControlLease lease)
        {
            if (lease == null || lease.IsReleased ||
                observedControlLeases.Count >= MAX_OBSERVED_CONTROL_OWNERS)
            {
                return false;
            }

            for (int i = 0; i < observedControlLeases.Count; i++)
            {
                if (ReferenceEquals(observedControlLeases[i], lease))
                    return false;
            }

            observedControlLeases.Add(lease);
            return true;
        }

        /// <summary>
        /// Detach one exact lease before native control effects. A departed
        /// remote owner does not prevent restoring this machine's local player;
        /// the captured local restore target and world are the relevant gates.
        /// Current successor presentation custody, not the remote owner stamp,
        /// decides whether the local controls may be restored.
        /// </summary>
        internal static bool ReleaseObservedControlLeaseWithPolicy(
            ObservedControlLease lease,
            ObservedControlLeaseReleaseHooks hooks,
            LocalSyncedCutscene exactRetiringEngine = null)
        {
            if (lease == null || lease.IsReleased)
                return false;

            if (!IsExactRetiringLocalEngineLease(
                    exactRetiringEngine,
                    lease))
            {
                exactRetiringEngine = null;
            }

            int index = -1;
            for (int i = 0; i < observedControlLeases.Count; i++)
            {
                if (ReferenceEquals(observedControlLeases[i], lease))
                {
                    index = i;
                    break;
                }
            }

            lease.MarkReleased();
            if (index < 0)
                return false;

            observedControlLeases.RemoveAt(index);
            if (observedControlLeases.Count > 0)
            {
                ObservedControlLease currentLease =
                    FindCurrentObservedControlLease(hooks);
                if (currentLease != null)
                {
                    bool showLetterbox = false;
                    for (int i = 0; i < observedControlLeases.Count; i++)
                    {
                        ObservedControlLease remaining =
                            observedControlLeases[i];
                        if (IsObservedControlLeaseTargetCurrent(
                                remaining,
                                hooks))
                        {
                            showLetterbox |= remaining.RequiresLetterbox;
                        }
                    }

                    // Existing leases already hold controls. Reassert only
                    // when no unleased presentation has taken custody while
                    // this exact lease was being detached.
                    if (!HasUnleasedControlSuccessorCustody(
                            hooks,
                            exactRetiringEngine,
                            lease))
                    {
                        if (currentLease != null &&
                            IsObservedControlLeaseTargetCurrent(
                                currentLease,
                                hooks))
                        {
                            InvokeControlReleaseEffectSafely(
                                () => hooks?.KeepLocalPlayerLocked?.Invoke(
                                    currentLease,
                                    showLetterbox));
                        }
                    }

                    return true;
                }
            }

            try
            {
                hooks?.OnNoLeases?.Invoke();
            }
            catch
            {
                // Lease/list cleanup is authoritative; quest repair scheduling
                // is a separate best-effort effect.
            }

            if (IsObservedControlLeaseTargetCurrent(lease, hooks))
            {
                if (!HasObservedControlSuccessorCustody(
                        hooks,
                        exactRetiringEngine,
                        lease))
                {
                    InvokeControlReleaseEffectSafely(
                        () => hooks?.RestoreLocalPlayerControls?.Invoke(
                            lease,
                            exactRetiringEngine));
                }
                else
                {
                    // Something else still holds the screen. The caller may
                    // give the controls back once it clears.
                    InvokeControlReleaseEffectSafely(
                        () => hooks?.OnRestoreDeferred?.Invoke(lease));
                }
            }

            return true;
        }

        internal static int ReleaseAllObservedControlLeasesWithPolicy(
            ObservedControlLeaseReleaseHooks hooks,
            bool scheduleNoLeaseRepair = true)
        {
            if (observedControlLeases.Count == 0)
                return 0;

            ObservedControlLease restoreTarget =
                FindCurrentObservedControlLease(hooks);
            ObservedControlLease[] detached = observedControlLeases.ToArray();
            foreach (ObservedControlLease lease in detached)
                lease?.MarkReleased();
            observedControlLeases.Clear();

            try
            {
                if (scheduleNoLeaseRepair)
                    hooks?.OnNoLeases?.Invoke();
            }
            catch
            {
                // Snapshot and lease cleanup remain authoritative.
            }

            if (restoreTarget != null &&
                IsObservedControlLeaseTargetCurrent(restoreTarget, hooks) &&
                !HasObservedControlSuccessorCustody(hooks) &&
                IsObservedControlLeaseTargetCurrent(restoreTarget, hooks))
            {
                InvokeControlReleaseEffectSafely(
                    () => hooks?.RestoreLocalPlayerControls?.Invoke(
                        restoreTarget,
                        null));
            }

            return detached.Length;
        }

        private static ObservedControlLease FindCurrentObservedControlLease(
            ObservedControlLeaseReleaseHooks hooks)
        {
            for (int i = observedControlLeases.Count - 1; i >= 0; i--)
            {
                ObservedControlLease lease = observedControlLeases[i];
                if (IsObservedControlLeaseTargetCurrent(lease, hooks))
                    return lease;
            }

            return null;
        }

        private static bool IsExactRetiringLocalEngineLease(
            LocalSyncedCutscene local,
            ObservedControlLease lease)
        {
            return local != null && lease != null &&
                   (ReferenceEquals(
                        local.RemoteExecutionControlLease,
                        lease) ||
                    ReferenceEquals(
                        local.DeferredControlRestoreLease,
                        lease)) &&
                   local.MirrorsRemoteExecution &&
                   local.RemoteExecutionFinished &&
                   !local.RemoteExecutionProtectionActive;
        }

        private static ObservedControlLease
            DetachProtectedMirroredControlLease(
                LocalSyncedCutscene local)
        {
            if (local == null)
                return null;

            ObservedControlLease lease =
                local.RemoteExecutionControlLease;
            if (lease != null && local.MirrorsRemoteExecution &&
                RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                    local.MirrorsRemoteExecution,
                    local.RemoteExecutionProtectionActive,
                    local.RemoteSession))
            {
                local.DeferredControlRestoreLease = lease;
                local.DeferredControlRestoreConsumed = false;
            }

            local.RemoteExecutionControlLease = null;
            return lease;
        }

        private static void RestoreDeferredControlLeaseAfterEngineFinish(
            LocalSyncedCutscene local,
            ObservedControlLease lease,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null || lease == null ||
                local.DeferredControlRestoreConsumed ||
                !ReferenceEquals(local.DeferredControlRestoreLease, lease))
            {
                return;
            }

            // Consume before entering native code so reentrant completion or
            // teardown cannot replay the one-shot restore receipt. A stale
            // target/world also consumes the receipt without touching native UI.
            local.DeferredControlRestoreConsumed = true;
            try
            {
                ObservedControlLeaseReleaseHooks releaseHooks =
                    hooks?.GetControlLeaseReleaseHooks?.Invoke();
                if (lease.IsReleased &&
                    IsExactRetiringLocalEngineLease(local, lease) &&
                    RestoreReleasedObservedControlLeaseWithPolicy(
                        lease,
                        releaseHooks,
                        local))
                {
                    // The shared policy above owns the exact target/world and
                    // successor checks plus the native restore callback.
                }
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            finally
            {
                if (ReferenceEquals(local.DeferredControlRestoreLease, lease))
                    local.DeferredControlRestoreLease = null;
            }
        }

        private static bool HasActiveLocalCutscenePresentationExceptExactRetiringEngine(
            LocalSyncedCutscene exactRetiringEngine,
            ObservedControlLease exactRetiringLease)
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (ReferenceEquals(local, exactRetiringEngine) &&
                    IsExactRetiringLocalEngineLease(
                        exactRetiringEngine,
                        exactRetiringLease))
                {
                    continue;
                }

                if (!local.CompletionSent ||
                    RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsObservedControlLeaseTargetCurrent(
            ObservedControlLease lease,
            ObservedControlLeaseReleaseHooks hooks)
        {
            if (lease?.LocalActor == null ||
                lease.LocalControlTarget == null ||
                lease.WorldNamespace == null ||
                hooks?.IsLocalActorCurrent == null ||
                hooks.IsLocalControlTargetCurrent == null ||
                hooks.IsWorldCurrent == null)
            {
                return false;
            }

            try
            {
                return hooks.IsWorldCurrent(
                           lease.WorldNamespace,
                           lease.WorldGeneration) &&
                       hooks.IsLocalActorCurrent(lease.LocalActor) &&
                       hooks.IsLocalControlTargetCurrent(
                           lease.LocalControlTarget) &&
                       hooks.IsWorldCurrent(
                           lease.WorldNamespace,
                           lease.WorldGeneration) &&
                       hooks.IsLocalActorCurrent(lease.LocalActor) &&
                       hooks.IsLocalControlTargetCurrent(
                           lease.LocalControlTarget);
            }
            catch
            {
                return false;
            }
        }

        internal static bool CanApplyObservedControlLeaseNativeEffect(
            ObservedControlLease lease,
            ObservedControlLeaseReleaseHooks hooks,
            bool requireNoSuccessorCustody,
            LocalSyncedCutscene exactRetiringEngine = null)
        {
            if (!IsObservedControlLeaseTargetCurrent(lease, hooks))
                return false;

            if (requireNoSuccessorCustody &&
                HasObservedControlSuccessorCustody(
                    hooks,
                    exactRetiringEngine,
                    lease))
            {
                return false;
            }

            return IsObservedControlLeaseTargetCurrent(lease, hooks);
        }

        internal static bool RestoreReleasedObservedControlLeaseWithPolicy(
            ObservedControlLease lease,
            ObservedControlLeaseReleaseHooks hooks,
            LocalSyncedCutscene exactRetiringEngine)
        {
            if (lease == null || !lease.IsReleased ||
                !IsExactRetiringLocalEngineLease(
                    exactRetiringEngine,
                    lease) ||
                !CanApplyObservedControlLeaseNativeEffect(
                    lease,
                    hooks,
                    requireNoSuccessorCustody: true,
                    exactRetiringEngine: exactRetiringEngine))
            {
                return false;
            }

            InvokeControlReleaseEffectSafely(
                () => hooks?.RestoreLocalPlayerControls?.Invoke(
                    lease,
                    exactRetiringEngine));
            return true;
        }

        internal static int ApplyObservedControlRestoreEffects(
            ObservedControlLease lease,
            ObservedControlLeaseReleaseHooks hooks,
            LocalSyncedCutscene exactRetiringEngine,
            ObservedControlRestoreEffects effects)
        {
            if (lease == null || effects == null)
                return 0;

            Action[] orderedEffects =
            {
                effects.StopMovement,
                effects.ClearPath,
                effects.RestoreCharacterControl,
                effects.EnableLocalPlayer
            };
            int applied = 0;
            foreach (Action effect in orderedEffects)
            {
                if (effect == null ||
                    !CanApplyObservedControlLeaseNativeEffect(
                        lease,
                        hooks,
                        requireNoSuccessorCustody: true,
                        exactRetiringEngine: exactRetiringEngine))
                {
                    break;
                }

                try
                {
                    effect();
                    applied++;
                }
                catch (Exception ex)
                {
                    // The next native effect is independently revalidated;
                    // one failed restoration effect must not skip safe cleanup.
                    ReportControlReleaseFailure(hooks, ex);
                }

                if (!CanApplyObservedControlLeaseNativeEffect(
                        lease,
                        hooks,
                        requireNoSuccessorCustody: true,
                        exactRetiringEngine: exactRetiringEngine))
                {
                    break;
                }
            }

            return applied;
        }

        private static void ReportControlReleaseFailure(
            ObservedControlLeaseReleaseHooks hooks,
            Exception exception)
        {
            try
            {
                hooks?.ReportFailure?.Invoke(exception);
            }
            catch
            {
                // Reporting cannot reattach or retain a retired exact lease.
            }
        }

        private static bool HasObservedControlSuccessorCustody(
            ObservedControlLeaseReleaseHooks hooks,
            LocalSyncedCutscene exactRetiringEngine = null,
            ObservedControlLease exactRetiringLease = null)
        {
            return FindCurrentObservedControlLease(hooks) != null ||
                   HasUnleasedControlSuccessorCustody(
                       hooks,
                       exactRetiringEngine,
                       exactRetiringLease);
        }

        private static bool HasUnleasedControlSuccessorCustody(
            ObservedControlLeaseReleaseHooks hooks,
            LocalSyncedCutscene exactRetiringEngine = null,
            ObservedControlLease exactRetiringLease = null)
        {
            // Missing native readers mean custody is unknown, not absent.
            // Never restore controls on the strength of an incomplete view.
            if (hooks?.HasIndependentLocalNpcVisualAuthority == null ||
                hooks.GetVisibleLocalDialogueWidgets == null)
            {
                return true;
            }

            if (HasActiveLocalCutscenePresentationExceptExactRetiringEngine(
                    exactRetiringEngine,
                    exactRetiringLease) ||
                (remoteCutsceneSession != null &&
                 IsSelectedRemoteCutsceneCurrent(remoteCutsceneSession)))
            {
                return true;
            }

            try
            {
                if (hooks?.HasIndependentLocalNpcVisualAuthority?.Invoke() ==
                    true)
                {
                    return true;
                }

                IReadOnlyCollection<object> widgets =
                    hooks.GetVisibleLocalDialogueWidgets.Invoke();
                return widgets == null || widgets.Count != 0;
            }
            catch
            {
                // Unknown native custody is a veto on restoring controls.
                return true;
            }
        }

        private static void InvokeControlReleaseEffectSafely(Action effect)
        {
            try
            {
                effect?.Invoke();
            }
            catch
            {
                // Control restoration failures must not reattach a retired
                // exact lease or undo its one-shot release state.
            }
        }

        internal static RemoteCutsceneSession SelectedRemoteCutscene =>
            remoteCutsceneSession;

        internal static IReadOnlyList<LocalSyncedCutscene>
            SnapshotLocalSyncedCutscenes() => localSyncedCutscenes.ToArray();

        internal static RemoteNpcVisualTail CurrentRemoteNpcVisualTail =>
            remoteNpcVisualTail;

        internal static IReadOnlyList<LocalNativeFlowUiToken>
            SnapshotLocalNativeFlowUiTokens() =>
                localNativeFlowUiTokens.ToArray();

        internal static bool TryCaptureLocalNativeFlowUiToken(
            CustomFlowScript source,
            object widget,
            object receipt,
            Func<bool> isReceiptCurrent,
            Func<bool> isWidgetCurrent,
            NativeFlowScriptLifetime lifetime,
            LocalNativeFlowUiToken priorWidgetToken,
            RemoteCutscenePresentationHooks hooks,
            out LocalNativeFlowUiToken token)
        {
            token = null;
            if (ReferenceEquals(source, null) ||
                ReferenceEquals(widget, null) ||
                ReferenceEquals(receipt, null) ||
                isReceiptCurrent == null || isWidgetCurrent == null ||
                lifetime == null ||
                !ReferenceEquals(lifetime.Source, source) ||
                !ReferenceEquals(lifetime.SessionCycle, nativeFlowSessionCycle) ||
                lifetime.EngineFinished ||
                !nativeFlowLifetimes.TryGetValue(source, out var registered) ||
                !ReferenceEquals(registered, lifetime) ||
                !IsLocalNativeFlowUiLifetimeCurrent(lifetime, hooks))
            {
                return false;
            }

            bool receiptCurrent;
            try
            {
                receiptCurrent = isReceiptCurrent();
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
            bool widgetCurrent;
            try
            {
                widgetCurrent = isWidgetCurrent();
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
            if (!receiptCurrent || !widgetCurrent ||
                !IsLocalNativeFlowUiLifetimeCurrent(lifetime, hooks))
                return false;

            // A flow may own multiple visible widgets. Replace only the exact
            // token captured at this invocation's prefix; never retire a
            // sibling widget or a reentrant successor on this same object.
            LocalNativeFlowUiToken[] widgetTokens =
                FindLocalNativeFlowUiTokens(widget);
            if (widgetTokens.Length > 1 ||
                (widgetTokens.Length == 1 &&
                 !ReferenceEquals(widgetTokens[0], priorWidgetToken)) ||
                (priorWidgetToken != null &&
                 !ReferenceEquals(priorWidgetToken.Widget, widget)))
            {
                return false;
            }

            var captured = new LocalNativeFlowUiToken
            {
                Widget = widget,
                Receipt = receipt,
                IsReceiptCurrent = isReceiptCurrent,
                IsWidgetCurrent = isWidgetCurrent,
                Source = source,
                Lifetime = lifetime,
                Actor = lifetime.LocalActor,
                WorldNamespace = lifetime.WorldNamespace,
                WorldGeneration = lifetime.WorldGeneration
            };
            if (priorWidgetToken != null)
                RetireLocalNativeFlowUiToken(priorWidgetToken);
            lifetime.LocalNativeFlowUiTokens.Add(captured);
            localNativeFlowUiTokens.Add(captured);
            lifetime.Promoted?.LocalNativeFlowUiTokens.Add(captured);
            token = captured;
            return true;
        }

        internal static LocalNativeFlowUiInvocation
            BeginLocalNativeFlowUiInvocation(
                string producerKey,
                object widget,
                Delegate continuation) =>
                    BeginLocalNativeFlowUiInvocationCore(
                        producerKey,
                        widget,
                        continuation);

        private static LocalNativeFlowUiInvocation
            BeginLocalNativeFlowUiInvocationCore(
                string producerKey,
                object widget,
                Delegate continuation)
        {
            if (string.IsNullOrEmpty(producerKey))
                return null;

            long revision = unchecked(++localNativeFlowUiInvocationRevision);
            if (revision == 0L)
                revision = unchecked(++localNativeFlowUiInvocationRevision);

            localNativeFlowUiLatestInvocationByProducer[producerKey] = revision;
            return new LocalNativeFlowUiInvocation
            {
                ProducerKey = producerKey,
                Revision = revision,
                Widget = widget,
                Continuation = continuation,
                PriorToken = GetCurrentLocalNativeFlowUiToken(widget)
            };
        }

        internal static bool IsCurrentLocalNativeFlowUiBinding(
            LocalNativeFlowUiBindingReads reads)
        {
            if (reads == null ||
                reads.ReadCurrentWidget == null ||
                reads.ReadWidgetVisible == null ||
                reads.ReadWidgetActive == null ||
                reads.ReadReceiptContinuation == null ||
                reads.ReadCurrentWidgetContinuation == null ||
                reads.ReadRegisteredSource == null ||
                reads.ReadCurrentSourceComponent == null ||
                reads.ReadReceiptGraph == null ||
                reads.ReadReceiptController == null ||
                reads.ReadCurrentGraphAgent == null ||
                reads.ReadCurrentControllerGraph == null ||
                reads.ReadControllerGameObject == null ||
                reads.ReadReceiptSourceWorldGameObject == null ||
                reads.ReadCurrentSourceTransformParent == null ||
                reads.ReadSourceEnabled == null ||
                reads.ReadSourceStarted == null ||
                reads.ReadSourceActive == null ||
                reads.ReadControllerEnabled == null ||
                reads.ReadControllerActive == null ||
                reads.ReadGraphRunning == null ||
                reads.ReadGraphPaused == null ||
                reads.ReadReceiptIsCurrent == null)
                return false;

            try
            {
                var evidence = new LocalNativeFlowUiBindingEvidence
                    {
                        Widget = reads.Widget,
                        CurrentWidget = ReadCurrentObject(reads.ReadCurrentWidget),
                        WidgetVisible = ReadCurrentFlag(reads.ReadWidgetVisible),
                        WidgetActive = ReadCurrentFlag(reads.ReadWidgetActive),
                        Continuation = reads.Continuation,
                        ReceiptContinuation = ReadCurrentDelegate(
                            reads.ReadReceiptContinuation),
                        CurrentWidgetContinuation = ReadCurrentDelegate(
                            reads.ReadCurrentWidgetContinuation),
                        Source = reads.Source,
                        RegisteredSource = ReadCurrentObject(
                            reads.ReadRegisteredSource),
                        CurrentSourceComponent = ReadCurrentObject(
                            reads.ReadCurrentSourceComponent),
                        Graph = reads.Graph,
                        ReceiptGraph = ReadCurrentObject(reads.ReadReceiptGraph),
                        Controller = reads.Controller,
                        ReceiptController = ReadCurrentObject(
                            reads.ReadReceiptController),
                        CurrentGraphAgent = ReadCurrentObject(
                            reads.ReadCurrentGraphAgent),
                        CurrentControllerGraph = ReadCurrentObject(
                            reads.ReadCurrentControllerGraph),
                        SourceGameObject = reads.SourceGameObject,
                        ControllerGameObject = ReadCurrentObject(
                            reads.ReadControllerGameObject),
                        ReceiptSourceWorldGameObject = ReadCurrentObject(
                            reads.ReadReceiptSourceWorldGameObject),
                        SourceTransformParent = reads.SourceTransformParent,
                        CurrentSourceTransformParent = ReadCurrentObject(
                            reads.ReadCurrentSourceTransformParent),
                        SourceEnabled = ReadCurrentFlag(reads.ReadSourceEnabled),
                        SourceStarted = ReadCurrentFlag(reads.ReadSourceStarted),
                        SourceActive = ReadCurrentFlag(reads.ReadSourceActive),
                        ControllerEnabled = ReadCurrentFlag(
                            reads.ReadControllerEnabled),
                        ControllerActive = ReadCurrentFlag(
                            reads.ReadControllerActive),
                        GraphRunning = ReadCurrentFlag(reads.ReadGraphRunning),
                        GraphPaused = ReadCurrentFlag(reads.ReadGraphPaused),
                        ReceiptIsCurrent = reads.ReadReceiptIsCurrent
                    };
                return IsCurrentLocalNativeFlowUiBinding(evidence);
            }
            catch
            {
                return false;
            }
        }

        private static object ReadCurrentObject(Func<object> read) =>
            read?.Invoke();

        private static Delegate ReadCurrentDelegate(Func<Delegate> read) =>
            read?.Invoke();

        private static bool ReadCurrentFlag(Func<bool> read) =>
            read?.Invoke() == true;

        internal static bool TryCompleteLocalNativeFlowUiInvocation(
            LocalNativeFlowUiInvocation invocation,
            bool originalExecuted,
            object currentWidget,
            Delegate currentContinuation,
            object receipt,
            Func<bool> isReceiptCurrent,
            Func<bool> isWidgetCurrent,
            CustomFlowScript source,
            NativeFlowScriptLifetime lifetime,
            RemoteCutscenePresentationHooks hooks,
            out LocalNativeFlowUiToken token)
        {
            token = null;
            if (!originalExecuted || invocation == null ||
                !ReferenceEquals(invocation.Continuation, currentContinuation))
                return false;
            if (string.IsNullOrEmpty(invocation.ProducerKey) ||
                !localNativeFlowUiLatestInvocationByProducer.TryGetValue(
                    invocation.ProducerKey,
                    out long latestRevision) ||
                latestRevision != invocation.Revision)
                return false;

            LocalNativeFlowUiToken priorWidgetToken =
                ReferenceEquals(invocation.Widget, currentWidget)
                    ? invocation.PriorToken
                    : null;

            return TryCaptureLocalNativeFlowUiToken(
                source, currentWidget, receipt, isReceiptCurrent,
                isWidgetCurrent, lifetime, priorWidgetToken, hooks,
                out token);
        }

        internal static LocalNativeFlowUiToken
            GetCurrentLocalNativeFlowUiToken(object exactWidget)
        {
            if (ReferenceEquals(exactWidget, null))
                return null;

            for (int i = localNativeFlowUiTokens.Count - 1; i >= 0; i--)
            {
                LocalNativeFlowUiToken token = localNativeFlowUiTokens[i];
                if (token != null && !token.Retired &&
                    ReferenceEquals(token.Widget, exactWidget))
                    return token;
            }
            return null;
        }

        private static LocalNativeFlowUiToken[] FindLocalNativeFlowUiTokens(
            object exactWidget)
        {
            var matches = new List<LocalNativeFlowUiToken>();
            for (int i = 0; i < localNativeFlowUiTokens.Count; i++)
            {
                LocalNativeFlowUiToken token = localNativeFlowUiTokens[i];
                if (token != null && !token.Retired &&
                    ReferenceEquals(token.Widget, exactWidget))
                    matches.Add(token);
            }
            return matches.ToArray();
        }

        internal static LocalNativeFlowUiToken[]
            SnapshotLocalNativeFlowUiTokensForWidget(object exactWidget) =>
                FindLocalNativeFlowUiTokens(exactWidget);

        internal static bool RemoveLocalNativeFlowUiToken(
            LocalNativeFlowUiToken exactToken)
        {
            if (exactToken == null || exactToken.Retired ||
                !localNativeFlowUiTokens.Contains(exactToken))
                return false;

            RetireLocalNativeFlowUiToken(exactToken);
            return true;
        }

        private static void RetireLocalNativeFlowUiToken(
            LocalNativeFlowUiToken token)
        {
            if (token == null)
                return;

            token.Retired = true;
            localNativeFlowUiTokens.Remove(token);
            token.Lifetime?.LocalNativeFlowUiTokens.Remove(token);
            token.Lifetime?.Promoted?.LocalNativeFlowUiTokens.Remove(token);
        }

        private static bool IsLocalNativeFlowUiLifetimeCurrent(
            NativeFlowScriptLifetime lifetime,
            RemoteCutscenePresentationHooks hooks)
        {
            if (lifetime == null || lifetime.LocalActor == null ||
                lifetime.WorldNamespace == null ||
                lifetime.WorldGeneration == 0UL ||
                !IsRemoteCutsceneWorldCurrent(
                    lifetime.WorldNamespace,
                    lifetime.WorldGeneration))
            {
                return false;
            }

            try
            {
                return hooks?.IsLocalCompletionActorCurrent?.Invoke(
                           lifetime.LocalActor) == true &&
                       IsRemoteCutsceneWorldCurrent(
                           lifetime.WorldNamespace,
                           lifetime.WorldGeneration);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
        }

        internal static bool IsCurrentLocalNativeFlowUiBinding(
            LocalNativeFlowUiBindingEvidence evidence)
        {
            if (evidence == null || evidence.Widget == null ||
                !ReferenceEquals(evidence.Widget, evidence.CurrentWidget) ||
                !evidence.WidgetVisible || !evidence.WidgetActive ||
                evidence.Continuation == null ||
                !ReferenceEquals(evidence.Continuation,
                    evidence.ReceiptContinuation) ||
                !ReferenceEquals(evidence.Continuation,
                    evidence.CurrentWidgetContinuation) ||
                evidence.Source == null ||
                !ReferenceEquals(evidence.Source, evidence.RegisteredSource) ||
                !ReferenceEquals(evidence.Source,
                    evidence.CurrentSourceComponent) ||
                evidence.Graph == null ||
                !ReferenceEquals(evidence.Graph, evidence.ReceiptGraph) ||
                evidence.Controller == null ||
                !ReferenceEquals(evidence.Controller,
                    evidence.ReceiptController) ||
                !ReferenceEquals(evidence.CurrentGraphAgent,
                    evidence.Controller) ||
                !ReferenceEquals(evidence.CurrentControllerGraph,
                    evidence.Graph) ||
                evidence.SourceGameObject == null ||
                !ReferenceEquals(evidence.SourceGameObject,
                    evidence.ControllerGameObject) ||
                evidence.ReceiptSourceWorldGameObject == null ||
                !ReferenceEquals(evidence.SourceTransformParent,
                    evidence.CurrentSourceTransformParent) ||
                !evidence.SourceEnabled || !evidence.SourceStarted ||
                !evidence.SourceActive || !evidence.ControllerEnabled ||
                !evidence.ControllerActive || !evidence.GraphRunning ||
                evidence.GraphPaused || evidence.ReceiptIsCurrent == null)
            {
                return false;
            }

            try
            {
                return evidence.ReceiptIsCurrent();
            }
            catch
            {
                return false;
            }
        }

        private static bool IsCurrentLocalNativeFlowUiToken(
            LocalSyncedCutscene local,
            LocalNativeFlowUiToken token,
            RemoteCutscenePresentationHooks hooks,
            IReadOnlyCollection<object> visibleWidgets)
        {
            if (local == null || token == null || token.Retired ||
                !localSyncedCutscenes.Contains(local) ||
                !local.LocalNativeFlowUiTokens.Contains(token) ||
                !ReferenceEquals(token.Lifetime?.Promoted, local) ||
                !token.Lifetime.LocalNativeFlowUiTokens.Contains(token) ||
                !ReferenceEquals(token.Lifetime?.Source, token.Source) ||
                !ReferenceEquals(local.NativeEngine, token.Source) ||
                !ReferenceEquals(token.Lifetime?.SessionCycle, nativeFlowSessionCycle) ||
                token.Lifetime.EngineFinished ||
                local.CompletionSent || local.PresentationAborted ||
                local.LocalCompletionActor == null ||
                !local.LocalCompletionActor.IsSameCurrentAdmissionAs(
                    token.Actor) ||
                !ReferenceEquals(local.WorldNamespace, token.WorldNamespace) ||
                local.WorldGeneration == 0UL ||
                local.WorldGeneration != token.WorldGeneration ||
                !IsLocalNativeFlowUiLifetimeCurrent(token.Lifetime, hooks))
            {
                return false;
            }

            if (visibleWidgets == null)
                return false;
            bool widgetVisible = false;
            foreach (object widget in visibleWidgets)
            {
                if (ReferenceEquals(widget, token.Widget))
                {
                    widgetVisible = true;
                    break;
                }
            }
            if (!widgetVisible)
                return false;

            try
            {
                return token.IsReceiptCurrent?.Invoke() == true &&
                       token.IsWidgetCurrent?.Invoke() == true &&
                       IsRemoteCutsceneWorldCurrent(
                           local.WorldNamespace,
                           local.WorldGeneration);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
        }

        private static bool HasExternalProtectedPresentationForCandidate(
            RemoteCutsceneSession candidate,
            LocalSyncedCutscene reciprocal,
            RemoteCutscenePresentationHooks hooks)
        {
            try
            {
                if (hooks?.HasExternalProtectedPresentation?.Invoke(candidate) == true ||
                    hooks?.HasIndependentLocalNpcVisualAuthority?.Invoke() == true)
                {
                    return true;
                }

                IReadOnlyCollection<object> visibleWidgets =
                    hooks?.GetVisibleLocalDialogueWidgets?.Invoke();
                if (visibleWidgets == null)
                    return true;

                foreach (object widget in visibleWidgets)
                {
                    bool hasCurrentExactToken = false;
                    if (reciprocal != null)
                    {
                        LocalNativeFlowUiToken[] tokens =
                            reciprocal.LocalNativeFlowUiTokens.ToArray();
                        foreach (LocalNativeFlowUiToken token in tokens)
                        {
                            if (!ReferenceEquals(token?.Widget, widget))
                                continue;

                            if (IsCurrentLocalNativeFlowUiToken(
                                    reciprocal,
                                    token,
                                    hooks,
                                    visibleWidgets))
                            {
                                hasCurrentExactToken = true;
                                break;
                            }

                            RetireLocalNativeFlowUiToken(token);
                        }
                    }

                    if (!hasCurrentExactToken)
                        return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return true;
            }
        }

        internal static bool MarkMirroredCutscenePresentationAborted(
            LocalSyncedCutscene local)
        {
            if (local == null)
                return false;

            bool newlyAborted = !local.PresentationAborted;
            local.PresentationAborted = true;
            local.CompletionSent = true;
            local.VisualTailActive = false;
            if (!local.RemoteExecutionProtectionActive)
                localSyncedCutscenes.Remove(local);
            return newlyAborted;
        }

        internal static bool AbortMirroredLocalCutsceneWithPolicy(
            LocalSyncedCutscene local,
            bool restoreControls,
            RemoteCutscenePresentationHooks hooks,
            Action cleanupBeforeLeaseRelease = null)
        {
            if (local == null)
                return false;

            bool newlyAborted =
                MarkMirroredCutscenePresentationAborted(local);
            if (!local.MirroredCompletionNotified)
            {
                local.MirroredCompletionNotified = true;
                try
                {
                    hooks?.NotifyDialogueOriginFinished?.Invoke(local);
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }
            }

            if (restoreControls)
            {
                try
                {
                    cleanupBeforeLeaseRelease?.Invoke();
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }

                // Detach before release. If the exact engine is still
                // protected, this records a one-shot restore receipt rather
                // than treating the released lease as current custody. Only
                // its later definitive finish may consume that receipt.
                ObservedControlLease lease =
                    DetachProtectedMirroredControlLease(local);
                ReleaseControlLeaseSafely(lease, hooks);
            }

            return newlyAborted;
        }

        internal static RetainedCutsceneReceiveOutcome
            ReceiveRemoteCutscenePresentation(
                CSteamID senderID,
                string scriptName,
                Vector3 originWorldPos,
                byte facing,
                string originZoneId,
                uint runId,
                bool lateJoin,
                bool requireProximity,
                float startedAt,
                RemoteCutscenePresentationHooks hooks,
                out RemoteCutsceneSession session)
        {
            session = null;
            RetainedCutsceneReceiveOutcome outcome =
                ReceiveRemoteCutsceneSession(
                    senderID,
                    scriptName,
                    originWorldPos,
                    facing,
                    originZoneId,
                    runId,
                    lateJoin,
                    requireProximity,
                    startedAt,
                    out RemoteCutsceneSession incoming,
                    out RetainedCutsceneSessionRecord _,
                    out RetainedCutsceneSessionRecord replaced);
            if (outcome == RetainedCutsceneReceiveOutcome.Duplicate)
            {
                // The receiver returns the exact existing owner session. A
                // duplicate is not a presentation restart: it may only retry
                // the narrowly gated Gerry campaign authorization path.
                session = incoming;
                TryAuthorizeAndApplyGerryCampaignSideEffects(
                    incoming,
                    hooks);
                return outcome;
            }
            if (outcome != RetainedCutsceneReceiveOutcome.Accepted ||
                incoming == null)
            {
                return outcome;
            }

            session = incoming;
            if (replaced?.Payload is RemoteCutsceneSession previous)
            {
                TerminateExactPresentationSafely(
                    previous,
                    "remote cutscene session replaced",
                    true,
                    hooks);
            }

            if (!IsRetainedRemoteCutsceneCurrent(incoming))
                return RetainedCutsceneReceiveOutcome.StaleAdmission;

            TryPromoteEligibleRemoteCutscene(hooks);
            if (ReferenceEquals(remoteCutsceneSession, incoming))
            {
                TryActivateSelectedRemoteCutscene(
                    incoming,
                    "cutscene trigger received",
                    incoming.RequireProximity,
                    hooks);
            }

            return outcome;
        }

        internal static bool TryAuthorizeAndApplyGerryCampaignSideEffects(
            RemoteCutsceneSession session,
            RemoteCutscenePresentationHooks hooks)
        {
            if (!IsEligibleForGerryCampaignAuthorization(session, hooks))
                return false;

            if (!session.Actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure _))
            {
                // A competing actor scope is temporary. Do not touch the
                // one-shot host evidence or the session authorization flag.
                return false;
            }

            using (actorScope)
            {
                if (!IsEligibleForGerryCampaignAuthorization(session, hooks))
                    return false;

                session.CampaignSideEffectsAuthorizationInProgress = true;
                try
                {
                    string rejectionCode;
                    bool authorized;
                    try
                    {
                        authorized = hooks
                            .TryAuthorizeGerryCampaignSideEffects(
                                session,
                                out rejectionCode);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                        return false;
                    }

                    if (!authorized)
                    {
                        try
                        {
                            hooks.LogGerryCampaignSideEffectRejection?.Invoke(
                                rejectionCode);
                        }
                        catch (Exception ex)
                        {
                            ReportPresentationFailure(hooks, ex);
                        }
                        return false;
                    }

                    // Evidence can be consumed by the authorizer. Recheck
                    // exact selection/admission/world before publishing the
                    // irreversible authorization or applying campaign state.
                    if (!IsEligibleForGerryCampaignAuthorization(
                            session,
                            hooks,
                            allowInProgress: true))
                    {
                        return false;
                    }

                    session.CampaignSideEffectsAuthorized = true;
                    try
                    {
                        hooks.ApplyGerryCampaignSideEffects?.Invoke(session);
                    }
                    catch (Exception ex)
                    {
                        // A successful authorization is final even if a
                        // downstream effect fails. Never spend/retry evidence
                        // or replay the campaign effect through a duplicate.
                        ReportPresentationFailure(hooks, ex);
                    }

                    return true;
                }
                finally
                {
                    session.CampaignSideEffectsAuthorizationInProgress = false;
                }
            }
        }

        private static bool IsEligibleForGerryCampaignAuthorization(
            RemoteCutsceneSession session,
            RemoteCutscenePresentationHooks hooks,
            bool allowInProgress = false)
        {
            if (session == null || hooks?.IsGerryCampaignSession == null ||
                hooks.TryAuthorizeGerryCampaignSideEffects == null ||
                hooks.ApplyGerryCampaignSideEffects == null ||
                session.CampaignSideEffectsAuthorized ||
                (!allowInProgress &&
                 session.CampaignSideEffectsAuthorizationInProgress) ||
                session.NeedsActivation || !session.HasScope ||
                !ReferenceEquals(remoteCutsceneSession, session) ||
                !IsSelectedRemoteCutsceneCurrent(session) ||
                !IsRemoteCutsceneActorCurrent(session.Actor) ||
                !IsRemoteCutsceneWorldCurrent(
                    session.WorldNamespace,
                    session.WorldGeneration))
            {
                return false;
            }

            try
            {
                return hooks.IsGerryCampaignSession(session);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
        }

        /// <summary>
        /// A Gerry dig-up write may run only while the actor admission that
        /// authorized it and the native world generation it was admitted under
        /// are both still current. Campaign authorization is one-shot and final,
        /// so this asks for no evidence; it only fences the later writes, which
        /// run native callbacks, against a replaced actor or world.
        /// </summary>
        internal static bool IsGerryWriteCurrent(
            CharacterActorContext actor,
            object worldNamespace,
            ulong worldGeneration)
        {
            return IsRemoteCutsceneActorCurrent(actor) &&
                   IsRemoteCutsceneWorldCurrent(worldNamespace, worldGeneration);
        }

        internal static bool TryPromoteEligibleRemoteCutscene(
            RemoteCutscenePresentationHooks hooks)
        {
            return TryPromoteRetainedRemoteCutscene(
                false,
                candidate => IsRemoteCutsceneCandidateEligible(
                    candidate,
                    hooks));
        }

        internal static bool TryActivateSelectedRemoteCutscene(
            RemoteCutsceneSession session,
            string reason,
            bool requireProximity,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null || session.IsParticipating ||
                !IsSelectedRemoteCutsceneCurrent(session))
            {
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(session.SenderID))
            {
                TerminateExactPresentationSafely(
                    session,
                    "remote cutscene sender left the online session",
                    true,
                    hooks);
                return false;
            }

            // Decision 87: a mirrored cutscene keeps today's path. An unscoped live-observation story cutscene is
            // scoped by the runner's live position, measured from this machine's live position.
            bool mirrored = hooks?.RequiresLocalFlowScriptMirror?.Invoke(session.ScriptName) == true;
            Vector3? runnerLive = hooks?.GetRemotePlayerPosition?.Invoke(session);
            Vector3? receiverLive = hooks?.GetFreshMirrorLocalPosition?.Invoke();
            bool runnerKnown = runnerLive.HasValue && receiverLive.HasValue;
            float distanceToRunner = float.PositiveInfinity;
            if (runnerKnown)
            {
                float dx = runnerLive.Value.x - receiverLive.Value.x;
                float dy = runnerLive.Value.y - receiverLive.Value.y;
                distanceToRunner = (float)Math.Sqrt(dx * dx + dy * dy);
            }

            if (!SceneTeleportSeams.AdmitsRemoteStart(
                    session.ScriptName,
                    session.OriginWorldPos != Vector3.zero || !string.IsNullOrEmpty(session.OriginZoneId),
                    mirrored,
                    runnerKnown,
                    distanceToRunner))
                return false;

            if (!RetainedCutsceneActorAdmission.IsCurrent(
                    session.Actor,
                    steamId => TryCaptureRemoteActor(
                            new CSteamID(steamId),
                            "retained remote cutscene activation",
                            out CharacterActorContext currentActor)
                        ? currentActor
                        : null))
            {
                TerminateExactPresentationSafely(
                    session,
                    "remote cutscene actor admission expired before activation",
                    true,
                    hooks);
                return false;
            }

            if (!session.Actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                if (actorFailure == CharacterHandleFailure.ActorContextMismatch &&
                    RetainedCutsceneActorAdmission.IsCurrent(
                        session.Actor,
                        steamId => TryCaptureRemoteActor(
                                new CSteamID(steamId),
                                "deferred remote cutscene activation",
                                out CharacterActorContext currentActor)
                            ? currentActor
                            : null))
                {
                    // A different actor scope is temporary. Keep the selected
                    // holding unchanged and let a later tick retry activation.
                    return false;
                }

                TerminateExactPresentationSafely(
                    session,
                    "remote cutscene actor binding expired before activation",
                    true,
                    hooks);
                return false;
            }

            using (actorScope)
            {
                if (!IsSelectedRemoteCutsceneCurrent(session))
                    return false;

                if (session.NeedsActivation)
                {
                    try
                    {
                        hooks?.PrepareActivation?.Invoke(session);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                        TerminateExactPresentationSafely(
                            session,
                            "remote cutscene activation callback failed",
                            true,
                            hooks);
                        return false;
                    }
                }

                if (!IsSelectedRemoteCutsceneCurrent(session))
                {
                    return false;
                }

                if (session.NeedsActivation)
                {
                    // Selection becomes authority only under the exact actor
                    // admission, before any world-effect callback can reenter.
                    session.NeedsActivation = false;
                    session.HasScope = true;
                    if (remoteNpcVisualTail != null)
                        remoteNpcVisualTail = null;
                    try
                    {
                        hooks?.ApplyActivationEffects?.Invoke(session);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                    }

                    if (!IsSelectedRemoteCutsceneCurrent(session))
                        return false;
                }

                // Reciprocal local execution must be considered before the
                // protected-engine veto. It binds the exact existing engine;
                // no second RunFlowScript is started.
                if (TryCoalesceReciprocalLocalCutscene(session, hooks))
                    return true;

                if (!IsRemoteCutsceneCandidateEligible(session, hooks))
                    return false;

                // A start sent to a late joiner is never replayed from its first line.
                if (!session.LateJoin &&
                    hooks?.RequiresLocalFlowScriptMirror?.Invoke(
                        session.ScriptName) == true &&
                    IsFreshMirroredCutsceneWithinParticipationScope(
                        session,
                        requireProximity,
                        hooks) &&
                    TryStartMirroredRemoteCutscene(session, hooks))
                {
                    return true;
                }

                return TryJoinObservedRemoteCutscene(
                    session,
                    reason ?? string.Empty,
                    requireProximity,
                    hooks);
            }
        }

        internal static bool TryCoalesceReciprocalLocalCutscene(
            RemoteCutsceneSession session,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null || hooks == null ||
                !IsSelectedRemoteCutsceneCurrent(session) ||
                !TryFindReciprocalLocalCutscene(
                    session,
                    out LocalSyncedCutscene local))
            {
                return false;
            }

            if (ReferenceEquals(local.RemoteSession, session) &&
                local.MirrorsRemoteExecution &&
                local.RemoteExecutionProtectionActive)
            {
                session.IsParticipating = true;
                SceneTeleportSeams.NotifyParticipantJoined(session.SenderID.m_SteamID);
                session.JoinWalkStarted = true;
                session.MirrorsLocalExecution = true;
                return true;
            }

            if (local.RemoteSession != null ||
                local.MirrorsRemoteExecution ||
                local.RemoteActor != null)
            {
                return false;
            }

            ObservedControlLease acquired = null;
            try
            {
                hooks.EnsureSharedDialogueOwner?.Invoke(session);
                if (!IsSelectedRemoteCutsceneCurrent(session) ||
                    !localSyncedCutscenes.Contains(local) ||
                    !IsReciprocalLocalCutscene(session, local))
                {
                    return false;
                }

                object originatingDialogue =
                    hooks.CaptureDialogueOrigin?.Invoke(session.Actor);
                acquired = hooks.AcquireControlLease?.Invoke(
                    session.Actor,
                    "coalesced mirrored FlowScript",
                    false);
                if (acquired == null ||
                    !IsSelectedRemoteCutsceneCurrent(session) ||
                    !localSyncedCutscenes.Contains(local) ||
                    !IsReciprocalLocalCutscene(session, local))
                {
                    ReleaseControlLeaseSafely(acquired, hooks);
                    return false;
                }

                // Bind all identity fields atomically only after every
                // pre-callback validation still names this exact candidate.
                local.MirroredDialogueLifetime ??=
                    new MirroredCutsceneDialogueLifetime(
                        originatingDialogue);
                local.MirrorsRemoteExecution = true;
                local.RemoteActor = session.Actor;
                local.RemoteSession = session;
                local.RemoteExecutionProtectionActive = true;
                local.RemoteExecutionControlLease = acquired;
                session.IsParticipating = true;
                SceneTeleportSeams.NotifyParticipantJoined(session.SenderID.m_SteamID);
                session.JoinWalkStarted = true;
                session.MirrorsLocalExecution = true;
                return true;
            }
            catch (Exception ex)
            {
                ReleaseControlLeaseSafely(acquired, hooks);
                ReportPresentationFailure(hooks, ex);
                return false;
            }
        }

        internal static bool TryStartMirroredRemoteCutscene(
            RemoteCutsceneSession session,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null || hooks == null ||
                !IsSelectedRemoteCutsceneCurrent(session) ||
                !IsFreshMirroredCutsceneWithinParticipationScope(
                    session,
                    session.RequireProximity,
                    hooks))
            {
                return false;
            }

            LocalSyncedCutscene local = null;
            ObservedControlLease acquired = null;
            NativeFlowScriptLifetime lifetime = null;
            try
            {
                // Establish the shared dialogue owner first, then capture its
                // exact record before control/native callbacks can replace it.
                hooks.EnsureSharedDialogueOwner?.Invoke(session);
                if (!IsSelectedRemoteCutsceneCurrent(session))
                    return false;

                object originatingDialogue =
                    hooks.CaptureDialogueOrigin?.Invoke(session.Actor);
                if (!IsSelectedRemoteCutsceneCurrent(session))
                    return false;

                lifetime = CreateNativeFlowScriptLifetime();
                if (!IsNativeFlowLifetimeCurrent(lifetime) ||
                    !ReferenceEquals(
                        lifetime.WorldNamespace,
                        session.WorldNamespace) ||
                    lifetime.WorldGeneration != session.WorldGeneration)
                {
                    return false;
                }

                local = new LocalSyncedCutscene
                {
                    ScriptName = session.ScriptName,
                    OriginWorldPos = session.OriginWorldPos,
                    OriginZoneId = session.OriginZoneId ?? string.Empty,
                    StartedAt = Time.realtimeSinceStartup,
                    WorldNamespace = lifetime.WorldNamespace,
                    WorldGeneration = lifetime.WorldGeneration,
                    MirrorsRemoteExecution = true,
                    SuppressCompletionBroadcast = true,
                    RemoteActor = session.Actor,
                    LocalCompletionActor = lifetime.LocalActor,
                    RemoteSession = session,
                    MirroredDialogueLifetime =
                        new MirroredCutsceneDialogueLifetime(
                            originatingDialogue),
                    RemoteExecutionProtectionActive = true
                };

                // Register before acquiring controls/starting native FlowScript;
                // either can synchronously invoke callbacks.
                localSyncedCutscenes.Add(local);
                if (!BindPromotedNativeFlow(lifetime, local))
                {
                    localSyncedCutscenes.Remove(local);
                    return false;
                }
                acquired = hooks.AcquireControlLease?.Invoke(
                    session.Actor,
                    "mirrored remote FlowScript",
                    false);
                if (acquired == null ||
                    !IsSelectedRemoteCutsceneCurrent(session) ||
                    !localSyncedCutscenes.Contains(local))
                {
                    ReleaseControlLeaseSafely(acquired, hooks);
                    local.RemoteExecutionProtectionActive = false;
                    localSyncedCutscenes.Remove(local);
                    return false;
                }

                local.RemoteExecutionControlLease = acquired;
                session.IsParticipating = true;
                SceneTeleportSeams.NotifyParticipantJoined(session.SenderID.m_SteamID);
                session.JoinWalkStarted = true;
                session.MirrorsLocalExecution = true;

                RemoteFlowScriptStartResult startResult;
                lifetime.RemoteStartInProgress = true;
                try
                {
                    CustomFlowScript.OnFinishedDelegate exactFinishedCallback =
                        CreateRemoteMirroredFlowFinishedCallback(
                            lifetime,
                            local);
                    startResult = hooks.RunFlowScript?.Invoke(
                            session.ScriptName,
                            local,
                            lifetime,
                            exactFinishedCallback) ??
                        new RemoteFlowScriptStartResult(
                            RemoteFlowStartDisposition.NotStarted,
                            null);
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                    startResult = new RemoteFlowScriptStartResult(
                        RemoteFlowStartDisposition.Indeterminate,
                        null);
                }
                finally
                {
                    lifetime.RemoteStartInProgress = false;
                }

                if (!ReferenceEquals(startResult.Engine, null))
                {
                    if (!BindReturnedMirroredNativeFlowForCleanup(
                            lifetime,
                            local,
                            startResult.Engine))
                    {
                        startResult = new RemoteFlowScriptStartResult(
                            RemoteFlowStartDisposition.Indeterminate,
                            null);
                    }
                    else if (lifetime.FinishCallbackObserved)
                    {
                        lifetime.EngineFinished = true;
                        DispatchNativeFlowCompletion(lifetime);
                    }
                }
                else if (lifetime.FinishCallbackObserved)
                {
                    // A thrown/null start has no returned engine identity to
                    // bind. The exact delegate invoked by this native start is
                    // still definite completion evidence for its captured
                    // record and permits cleanup without releasing early.
                    lifetime.EngineFinished = true;
                    DispatchNativeFlowCompletion(lifetime);
                }

                RemoteFlowStartDisposition startDisposition =
                    !ReferenceEquals(startResult.Engine, null)
                        ? RemoteFlowStartDisposition.Started
                        : startResult.Disposition;

                if (startDisposition ==
                    RemoteFlowStartDisposition.Started)
                {
                    return true;
                }

                // A synchronous exact finish callback can terminalize the
                // just-created engine before the native start wrapper returns.
                // Never reopen its guard or tear down a successor here.
                if (lifetime.FinishCallbackObserved &&
                    local.RemoteExecutionFinished)
                {
                    return true;
                }

                if (startDisposition ==
                    RemoteFlowStartDisposition.Indeterminate)
                {
                    if (!local.RemoteExecutionProtectionActive)
                        return true;

                    local.PresentationAborted = true;
                    local.CompletionSent = true;
                    local.VisualTailActive = false;
                    local.DeferredControlRestoreLease = acquired;
                    local.DeferredControlRestoreConsumed = false;
                    ReleaseControlLeaseSafely(acquired, hooks);
                    local.RemoteExecutionControlLease = null;
                    return true;
                }

                local.RemoteExecutionProtectionActive = false;
                localSyncedCutscenes.Remove(local);
                ReleaseControlLeaseSafely(acquired, hooks);
                session.IsParticipating = false;
                session.JoinWalkStarted = false;
                session.MirrorsLocalExecution = false;
                return false;
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                if (local != null)
                {
                    local.RemoteExecutionProtectionActive = false;
                    localSyncedCutscenes.Remove(local);
                }
                ReleaseControlLeaseSafely(acquired, hooks);
                session.IsParticipating = false;
                session.JoinWalkStarted = false;
                session.MirrorsLocalExecution = false;
                return false;
            }
        }

        private static CustomFlowScript.OnFinishedDelegate
            CreateRemoteMirroredFlowFinishedCallback(
                NativeFlowScriptLifetime lifetime,
                LocalSyncedCutscene local)
        {
            return completedScript =>
            {
                if (lifetime == null || local == null ||
                    !ReferenceEquals(lifetime.Promoted, local) ||
                    lifetime.CompletionDispatched ||
                    lifetime.FinishCallbackObserved)
                {
                    return;
                }

                lifetime.FinishCallbackObserved = true;
                lifetime.FinishedScriptName =
                    completedScript ?? local.ScriptName;
                // RunFlowScript may synchronously call this delegate before
                // returning its engine. Defer terminalization until the exact
                // returned engine is bound so its lease can be released with
                // proof of exact engine ownership.
                if (ReferenceEquals(lifetime.Source, null))
                {
                    if (lifetime.RemoteStartInProgress)
                        return;

                    // If the engine is still unknown after the native start
                    // unwound, this exact callback itself is the only available
                    // terminal receipt. It can release the captured record's
                    // guard but cannot establish a replacement authority.
                    if (ReferenceEquals(local.NativeEngine, null))
                    {
                        lifetime.EngineFinished = true;
                        DispatchNativeFlowCompletion(lifetime);
                    }
                    return;
                }

                if (!ReferenceEquals(local.NativeEngine, lifetime.Source))
                {
                    return;
                }

                lifetime.EngineFinished = true;
                DispatchNativeFlowCompletion(lifetime);
            };
        }

        private static bool IsFreshMirroredCutsceneWithinParticipationScope(
            RemoteCutsceneSession session,
            bool requireProximity,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null || hooks == null ||
                !IsSelectedRemoteCutsceneCurrent(session))
            {
                return false;
            }

            Vector3? remotePosition =
                hooks.GetRemotePlayerPosition?.Invoke(session);
            if (!remotePosition.HasValue)
                return false;

            Vector3? localPosition =
                hooks.GetFreshMirrorLocalPosition?.Invoke();
            if (requireProximity && !localPosition.HasValue)
            {
                return false;
            }

            string localZoneId =
                hooks.GetFreshMirrorLocalZoneId?.Invoke() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(session.OriginZoneId) &&
                !string.Equals(
                    localZoneId,
                    session.OriginZoneId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (requireProximity &&
                hooks.IsWithinParticipationScope?.Invoke(
                    remotePosition.Value) != true)
            {
                return false;
            }

            return IsSelectedRemoteCutsceneCurrent(session);
        }

        private static bool TryJoinObservedRemoteCutscene(
            RemoteCutsceneSession session,
            string reason,
            bool requireProximity,
            RemoteCutscenePresentationHooks hooks)
        {
            if (hooks?.GetRemotePlayerPosition == null ||
                hooks.BeginObservedMovement == null ||
                hooks.StartObservedJoinWalk == null)
            {
                return false;
            }

            Vector3? livePosition = null;
            ObservedControlLease acquired = null;
            ObservedMovementPresentation movement = null;
            try
            {
                livePosition = hooks.GetRemotePlayerPosition(session);
                if (!livePosition.HasValue)
                    return false;
                if (requireProximity &&
                    hooks.IsWithinParticipationScope?.Invoke(
                        livePosition.Value) == false)
                {
                    session.ScopeRejectionLogged = true;
                    return false;
                }

                hooks.ApplyParticipantFacing?.Invoke(session);
                if (!IsSelectedRemoteCutsceneCurrent(session))
                    return false;

                acquired = hooks.AcquireControlLease?.Invoke(
                    session.Actor,
                    "observed remote cutscene",
                    true);
                if (acquired == null ||
                    !IsSelectedRemoteCutsceneCurrent(session))
                {
                    ReleaseControlLeaseSafely(acquired, hooks);
                    return false;
                }

                // The participant's clicks go to the player running the scene,
                // who steps its lines for everyone (decision 12-02: any player
                // advances dialogue). Captured once; released when the scene ends.
                hooks.EnsureObservedDialogueOwner?.Invoke(session);
                session.ObservedDialogueLifetime ??=
                    new MirroredCutsceneDialogueLifetime(
                        hooks.CaptureDialogueOrigin?.Invoke(session.Actor));
                if (!IsSelectedRemoteCutsceneCurrent(session))
                {
                    ReleaseObservedDialogueSafely(session, hooks);
                    ReleaseControlLeaseSafely(acquired, hooks);
                    return false;
                }

                session.ParticipationControlLease = acquired;
                session.IsParticipating = true;
                SceneTeleportSeams.NotifyParticipantJoined(session.SenderID.m_SteamID);
                session.JoinWalkStarted = true;
                movement = hooks.BeginObservedMovement(session);
                if (movement == null ||
                    !IsSelectedRemoteCutsceneCurrent(session))
                {
                    session.MovementPresentation = movement;
                    CleanupExactObservedParticipation(
                        session,
                        "observed movement expired during join",
                        hooks);
                    return false;
                }

                session.MovementPresentation = movement;
                if (!hooks.StartObservedJoinWalk(
                        movement,
                        session,
                        livePosition.Value,
                        session.Facing) ||
                    !IsSelectedRemoteCutsceneCurrent(session))
                {
                    CleanupExactObservedParticipation(
                        session,
                        "observed join walk failed",
                        hooks);
                    return false;
                }

                hooks.ApplyRemoteCamera?.Invoke(session);
                return IsSelectedRemoteCutsceneCurrent(session);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                if (session.ParticipationControlLease != null ||
                    session.MovementPresentation != null)
                {
                    CleanupExactObservedParticipation(
                        session,
                        "observed remote cutscene join failed",
                        hooks);
                }
                else
                {
                    if (movement != null)
                        EndObservedMovementSafely(
                            movement,
                            "observed remote cutscene join failed",
                            hooks);
                    ReleaseControlLeaseSafely(acquired, hooks);
                }
                return false;
            }
        }

        internal static RemoteCutsceneCompletionAttempt
            CompleteRemoteCutscenePresentation(
                RetainedCutsceneCompletionTicket ticket,
                RemoteCutscenePresentationHooks hooks)
        {
            RemoteCutsceneSession session = null;
            RetainedCutsceneSessionRecord completed = null;
            RemoteCutsceneCompletionAttempt attempt;
            try
            {
                attempt = DispatchRemoteCutsceneCompletion(
                    ticket,
                    (captured, exactRecord) =>
                        hooks?.ApplyCompletionEffects?.Invoke(
                            captured,
                            exactRecord),
                    out session,
                    out completed);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                // Dispatch invokes callbacks only after exact detach. Preserve
                // terminal processing even if one callback aborted midway.
                attempt = ticket?.ExactRecord != null &&
                          ticket.ExactRecord.IsReleased &&
                          ReferenceEquals(completed, ticket.ExactRecord)
                    ? RemoteCutsceneCompletionAttempt.Completed
                    : RemoteCutsceneCompletionAttempt.Stale;
            }

            if (attempt == RemoteCutsceneCompletionAttempt.Deferred)
            {
                if (!DeferRemoteCutsceneCompletion(ticket))
                {
                    ReportPresentationFailure(
                        hooks,
                        new InvalidOperationException(
                            "Could not retain a conflicting-scope completion."));
                }
                return attempt;
            }

            RemoveDeferredRemoteCutsceneCompletion(ticket);
            if (attempt != RemoteCutsceneCompletionAttempt.Completed ||
                session == null ||
                !ReferenceEquals(completed, ticket?.ExactRecord))
            {
                return attempt;
            }

            FinalizeCompletedRemoteCutscene(session, completed, hooks);
            TryPromoteAndActivateNextRemoteCutscene(
                "retained session promoted after completion",
                hooks);

            return RemoteCutsceneCompletionAttempt.Completed;
        }

        internal static RemoteCutsceneCompletionAttempt
            CompleteRemoteCutscenePresentation(
                CSteamID senderID,
                string scriptName,
                Vector3 originWorldPos,
                string originZoneId,
                uint runId,
                RemoteCutscenePresentationHooks hooks)
        {
            return TryCaptureRemoteCutsceneCompletion(
                       senderID,
                       scriptName,
                       originWorldPos,
                       originZoneId,
                       runId,
                       out RemoteCutsceneSession _,
                       out RetainedCutsceneCompletionTicket ticket)
                ? CompleteRemoteCutscenePresentation(ticket, hooks)
                : RemoteCutsceneCompletionAttempt.Stale;
        }

        internal static int DrainRemoteCutscenePresentations(
            RemoteCutscenePresentationHooks hooks)
        {
            int completedCount = 0;
            while (TryGetDeferredRemoteCutsceneCompletion(
                       out RetainedCutsceneCompletionTicket ticket))
            {
                RemoteCutsceneCompletionAttempt attempt =
                    CompleteRemoteCutscenePresentation(ticket, hooks);
                if (attempt == RemoteCutsceneCompletionAttempt.Deferred)
                    break;
                if (attempt == RemoteCutsceneCompletionAttempt.Completed)
                    completedCount++;
            }

            return completedCount;
        }

        internal static IReadOnlyList<RetainedCutsceneSessionRecord>
            ExpireRemoteCutscenePresentations(
                float now,
                float timeoutSeconds,
                RemoteCutscenePresentationHooks hooks)
        {
            return ExpireRemoteCutsceneSessions(
                now,
                timeoutSeconds,
                record =>
                {
                    if (record?.Payload is RemoteCutsceneSession session)
                    {
                        TerminateExactPresentationSafely(
                            session,
                            "retained remote cutscene expired or its actor/world admission changed",
                            true,
                            hooks);
                    }
                });
        }

        internal static bool ShouldDeferUnselectedRetainedCutsceneWalk(
            CSteamID senderID,
            out RemoteCutsceneSession retainedSession)
        {
            retainedSession = null;
            return TryGetRetainedRemoteCutscene(senderID, out retainedSession) &&
                   !IsSelectedRemoteCutsceneCurrent(retainedSession);
        }

        internal static bool TryBeginRemoteCutsceneWalkIngress(
            CSteamID senderID)
        {
            return TryBeginRemoteCutsceneWalkIngress(senderID, null);
        }

        internal static bool TryBeginRemoteCutsceneWalkIngress(
            CSteamID senderID,
            Action continueSelectedIngress)
        {
            // A retained but unselected peer is not a presentation owner. Drop
            // its walk before attempting the selected owner's actor scope.
            if (ShouldDeferUnselectedRetainedCutsceneWalk(
                senderID,
                out RemoteCutsceneSession _))
            {
                return true;
            }

            continueSelectedIngress?.Invoke();
            return false;
        }

        internal static bool IsRemoteNpcVisualTailCurrent(
            RemoteNpcVisualTail tail,
            float now,
            float ttlSeconds)
        {
            return tail != null &&
                   now - tail.StartedAt < ttlSeconds &&
                   tail.Actor != null &&
                   tail.Actor.SteamId == tail.SenderID.m_SteamID &&
                   ReferenceEquals(
                       tail.Session?.Actor,
                       tail.Actor) &&
                   IsRemoteCutsceneActorCurrent(tail.Actor) &&
                   IsRemoteCutsceneWorldCurrent(
                       tail.WorldNamespace,
                       tail.WorldGeneration);
        }

        internal static LocalSyncedCutscene
            RegisterLocalSyncedCutsceneEngine(
                string scriptName,
                Vector3 originWorldPos,
                string originZoneId,
                float startedAt,
                uint runId,
                CharacterActorContext localCompletionActor = null)
        {
            if (string.IsNullOrWhiteSpace(scriptName) ||
                !TryCaptureRemoteCutsceneWorld(
                    out object worldNamespace,
                    out ulong worldGeneration))
            {
                return null;
            }

            var local = new LocalSyncedCutscene
            {
                ScriptName = scriptName,
                OriginWorldPos = originWorldPos,
                OriginZoneId = originZoneId ?? string.Empty,
                RunId = runId,
                StartedAt = startedAt,
                WorldNamespace = worldNamespace,
                WorldGeneration = worldGeneration,
                LocalCompletionActor = localCompletionActor
            };
            localSyncedCutscenes.Add(local);
            return local;
        }

        private static bool IsRemoteCutsceneCandidateEligible(
            RemoteCutsceneSession candidate,
            RemoteCutscenePresentationHooks hooks)
        {
            if (candidate == null ||
                !IsRetainedRemoteCutsceneCurrent(candidate))
            {
                return false;
            }

            bool hasReciprocal = TryFindReciprocalLocalCutscene(
                candidate,
                out LocalSyncedCutscene reciprocal);
            if (HasExternalProtectedPresentationForCandidate(
                    candidate,
                    hasReciprocal ? reciprocal : null,
                    hooks))
            {
                return false;
            }

            return !HasActiveLocalCutscenePresentation() || hasReciprocal;
        }

        private static bool HasOnlyReciprocalLocalCutscene(
            RemoteCutsceneSession candidate)
        {
            int protectedCount = 0;
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                bool protectedEngine = !local.CompletionSent ||
                    RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession);
                if (!protectedEngine)
                    continue;

                protectedCount++;
                if (!IsReciprocalLocalCutscene(candidate, local))
                    return false;
            }

            return protectedCount == 1;
        }

        private static bool TryFindReciprocalLocalCutscene(
            RemoteCutsceneSession candidate,
            out LocalSyncedCutscene local)
        {
            local = null;
            int matches = 0;
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene current = localSyncedCutscenes[i];
                if (!IsReciprocalLocalCutscene(candidate, current))
                    continue;
                local = current;
                matches++;
            }

            if (matches == 1 && HasOnlyReciprocalLocalCutscene(candidate))
                return true;

            local = null;
            return false;
        }

        private static bool IsReciprocalLocalCutscene(
            RemoteCutsceneSession candidate,
            LocalSyncedCutscene local)
        {
            if (candidate == null || local == null ||
                !localSyncedCutscenes.Contains(local) ||
                local.CompletionSent || local.PresentationAborted ||
                !string.Equals(
                    local.ScriptName,
                    candidate.ScriptName,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(
                    local.OriginZoneId ?? string.Empty,
                    candidate.OriginZoneId ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase) ||
                local.WorldNamespace == null ||
                !ReferenceEquals(
                    local.WorldNamespace,
                    candidate.WorldNamespace) ||
                local.WorldGeneration == 0UL ||
                local.WorldGeneration != candidate.WorldGeneration ||
                !AreSameRemoteCutsceneOrigin(
                    local.OriginWorldPos,
                    candidate.OriginWorldPos))
            {
                return false;
            }

            if (local.RemoteSession == null)
                return !local.MirrorsRemoteExecution &&
                       local.RemoteActor == null;

            return ReferenceEquals(local.RemoteSession, candidate) &&
                   local.MirrorsRemoteExecution &&
                   local.RemoteActor != null &&
                   local.RemoteActor.IsSameCurrentAdmissionAs(
                       candidate.Actor);
        }

        private static void TryPromoteAndActivateNextRemoteCutscene(
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (remoteCutsceneSession == null)
                TryPromoteEligibleRemoteCutscene(hooks);

            RemoteCutsceneSession next = remoteCutsceneSession;
            if (next != null && !next.IsParticipating)
            {
                TryActivateSelectedRemoteCutscene(
                    next,
                    reason,
                    next.RequireProximity,
                    hooks);
            }
        }

        /// <summary>
        /// Ends exactly <paramref name="session"/>'s presentation. When
        /// <paramref name="promoteNext"/> is false (the lobby is ending) the
        /// teardown does not start the next retained cutscene.
        /// </summary>
        private static void TerminateExactPresentationSafely(
            RemoteCutsceneSession session,
            string reason,
            bool restoreControls,
            RemoteCutscenePresentationHooks hooks,
            bool promoteNext = true)
        {
            if (session == null)
                return;

            // Detach exact identities and resource references before native
            // cleanup callbacks can admit or complete a successor.
            ReleaseRemoteCutsceneSession(session);
            if (ReferenceEquals(remoteCutsceneSession, session))
                remoteCutsceneSession = null;
            if (ReferenceEquals(remoteNpcVisualTail?.Session, session))
                remoteNpcVisualTail = null;

            for (int i = localSyncedCutscenes.Count - 1; i >= 0; i--)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!ReferenceEquals(local.RemoteSession, session))
                    continue;

                local.PresentationAborted = true;
                local.CompletionSent = true;
                local.VisualTailActive = false;
                if (!RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession))
                {
                    localSyncedCutscenes.RemoveAt(i);
                }

                if (!local.MirroredCompletionNotified)
                {
                    local.MirroredCompletionNotified = true;
                    try
                    {
                        hooks?.NotifyDialogueOriginFinished?.Invoke(local);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                    }
                }

                ObservedControlLease mirroredLease =
                    local.RemoteExecutionControlLease;
                bool nativeEngineStillProtected =
                    RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession);
                if (nativeEngineStillProtected && mirroredLease != null)
                {
                    local.DeferredControlRestoreLease = mirroredLease;
                    local.DeferredControlRestoreConsumed = false;
                }
                local.RemoteExecutionControlLease = null;
                ReleaseControlLeaseSafely(mirroredLease, hooks);
            }

            ObservedMovementPresentation movement =
                session.MovementPresentation;
            ObservedControlLease participationLease =
                session.ParticipationControlLease;
            session.MovementPresentation = null;
            session.ParticipationControlLease = null;
            SceneTeleportSeams.NotifySceneEnded(session.SenderID.m_SteamID);
            ReleaseObservedDialogueSafely(session, hooks);
            session.IsParticipating = false;
            session.JoinWalkStarted = false;

            EndObservedMovementSafely(movement, reason, hooks);
            RestoreRemoteCameraSafely(session, reason, hooks);
            ReleaseControlLeaseSafely(participationLease, hooks);
            if (promoteNext && remoteCutsceneSession == null)
                TryPromoteEligibleRemoteCutscene(hooks);
        }

        private static void FinalizeCompletedRemoteCutscene(
            RemoteCutsceneSession session,
            RetainedCutsceneSessionRecord completed,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null || completed == null ||
                !completed.IsReleased)
            {
                return;
            }

            if (session.CompletionWasSelected &&
                !session.MirrorsLocalExecution &&
                !session.NeedsActivation &&
                session.HasScope &&
                remoteCutsceneSession == null &&
                remoteNpcVisualTail == null &&
                IsRemoteCutsceneActorCurrent(session.Actor) &&
                IsRemoteCutsceneWorldCurrent(
                    completed.WorldNamespace,
                    completed.WorldGeneration))
            {
                remoteNpcVisualTail = new RemoteNpcVisualTail
                {
                    SenderID = session.SenderID,
                    Session = session,
                    Actor = session.Actor,
                    WorldNamespace = completed.WorldNamespace,
                    WorldGeneration = completed.WorldGeneration,
                    StartedAt = Time.realtimeSinceStartup
                };
            }

            try
            {
                hooks?.RememberCompletedPresentation?.Invoke(
                    session,
                    completed);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }

            bool detachObservedParticipant =
                session.IsParticipating && !session.MirrorsLocalExecution;
            ObservedMovementPresentation movement =
                detachObservedParticipant ? session.MovementPresentation : null;
            ObservedControlLease participationLease =
                detachObservedParticipant
                    ? session.ParticipationControlLease
                    : null;
            session.MovementPresentation = null;
            session.ParticipationControlLease = null;
            SceneTeleportSeams.NotifySceneEnded(session.SenderID.m_SteamID);
            ReleaseObservedDialogueSafely(session, hooks);
            session.IsParticipating = false;
            session.JoinWalkStarted = false;

            if (detachObservedParticipant)
            {
                EndObservedMovementSafely(
                    movement,
                    "remote cutscene completed",
                    hooks);
                bool stillOwnsParticipantFacing =
                    session.CompletionWasSelected &&
                    remoteCutsceneSession == null &&
                    !HasActiveLocalCutscenePresentation() &&
                    IsRemoteCutsceneActorCurrent(session.Actor) &&
                    IsRemoteCutsceneWorldCurrent(
                        completed.WorldNamespace,
                        completed.WorldGeneration);
                if (stillOwnsParticipantFacing)
                {
                    stillOwnsParticipantFacing =
                        !HasExternalProtectedPresentationForCandidate(
                            session,
                            null,
                            hooks);
                }
                stillOwnsParticipantFacing =
                    stillOwnsParticipantFacing &&
                    IsRemoteCutsceneActorCurrent(session.Actor) &&
                    IsRemoteCutsceneWorldCurrent(
                        completed.WorldNamespace,
                        completed.WorldGeneration);
                if (stillOwnsParticipantFacing)
                {
                    try
                    {
                        hooks?.ApplyParticipantFacing?.Invoke(session);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                    }
                }
            }

            RestoreRemoteCameraSafely(
                session,
                "remote cutscene completed",
                hooks);
            ReleaseControlLeaseSafely(participationLease, hooks);
        }

        private static void CleanupExactObservedParticipation(
            RemoteCutsceneSession session,
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null)
                return;

            ObservedMovementPresentation movement =
                session.MovementPresentation;
            ObservedControlLease lease = session.ParticipationControlLease;
            session.MovementPresentation = null;
            session.ParticipationControlLease = null;
            SceneTeleportSeams.NotifySceneEnded(session.SenderID.m_SteamID);
            ReleaseObservedDialogueSafely(session, hooks);
            session.IsParticipating = false;
            session.JoinWalkStarted = false;
            EndObservedMovementSafely(movement, reason, hooks);
            RestoreRemoteCameraSafely(session, reason, hooks);
            ReleaseControlLeaseSafely(lease, hooks);
        }

        // The observed scene ended for this participant: close the shared
        // dialogue it joined, exactly once, and only the record it captured.
        private static void ReleaseObservedDialogueSafely(
            RemoteCutsceneSession session,
            RemoteCutscenePresentationHooks hooks)
        {
            MirroredCutsceneDialogueLifetime lifetime =
                session?.ObservedDialogueLifetime;
            if (lifetime == null)
                return;
            session.ObservedDialogueLifetime = null;
            try
            {
                lifetime.NotifyCompletion(exactRecord =>
                    hooks?.ReleaseObservedDialogue?.Invoke(
                        session.Actor,
                        exactRecord));
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static void EndObservedMovementSafely(
            ObservedMovementPresentation movement,
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (movement == null)
                return;
            try
            {
                hooks?.EndObservedMovement?.Invoke(movement, reason);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static void RestoreRemoteCameraSafely(
            RemoteCutsceneSession session,
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (session == null)
                return;
            try
            {
                hooks?.RestoreRemoteCamera?.Invoke(session, reason);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static void ReleaseControlLeaseSafely(
            ObservedControlLease lease,
            RemoteCutscenePresentationHooks hooks,
            LocalSyncedCutscene exactRetiringEngine = null)
        {
            if (lease == null)
                return;
            try
            {
                LocalSyncedCutscene exactEngine =
                    IsExactRetiringLocalEngineLease(
                        exactRetiringEngine,
                        lease)
                        ? exactRetiringEngine
                        : null;
                hooks?.ReleaseControlLease?.Invoke(lease, exactEngine);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static void ReportPresentationFailure(
            RemoteCutscenePresentationHooks hooks,
            Exception exception)
        {
            if (exception == null)
                return;
            try
            {
                hooks?.ReportFailure?.Invoke(exception);
            }
            catch
            {
                // Diagnostics cannot compromise exact terminal cleanup.
            }
        }

        /// <summary>
        /// Finalizes the exact native FlowScript whose completion delegate
        /// fired. The caller reaches this only after entering the captured
        /// actor scope; state/resource ownership is finalized here so a
        /// throwing native release cannot strand the guard.
        /// </summary>
        internal static bool CompleteMirroredRemoteCutsceneEngine(
            LocalSyncedCutscene local,
            string scriptName,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null ||
                !localSyncedCutscenes.Contains(local) ||
                !local.MirrorsRemoteExecution ||
                !local.RemoteExecutionProtectionActive ||
                local.RemoteExecutionFinished ||
                local.RemoteActor == null ||
                !string.Equals(
                    local.ScriptName,
                    scriptName ?? local.ScriptName,
                    StringComparison.OrdinalIgnoreCase) ||
                !IsRemoteCutsceneActorCurrent(local.RemoteActor) ||
                !IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                return false;
            }

            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle currentHandle,
                    out CharacterHandleFailure _) ||
                currentHandle.SteamId != local.RemoteActor.SteamId ||
                !local.RemoteActor.TryEnter(
                    out CharacterActorScope exactActorScope,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            using (exactActorScope)
            {
                // The exact engine callback is authoritative for termination.
                // Detach all ownership before callbacks can synchronously replace
                // a selected session or its native presentation.
                local.RemoteExecutionFinished = true;
                local.PendingRemoteEngineCompletion = false;
                local.PendingRemoteEngineCompletionPostScopeRetry = false;
                local.PendingRemoteEngineCompletionScriptName = null;
                local.PendingRemoteEngineCompletionAttempts = 0;
                local.PendingRemoteEngineCompletionStartedAt = 0f;
                local.PendingRemoteEngineTerminalCleanup = false;
                local.VisualTailActive = false;
                local.RemoteExecutionProtectionActive = false;
                ObservedControlLease exactLease =
                    local.RemoteExecutionControlLease;
                ObservedControlLease deferredRestoreLease =
                    local.DeferredControlRestoreLease;
                RemoteCutsceneSession exactSession = local.RemoteSession;
                local.RemoteSession = null;
                if (exactSession != null)
                {
                    ReleaseRemoteCutsceneSession(exactSession);
                    if (ReferenceEquals(remoteCutsceneSession, exactSession))
                        remoteCutsceneSession = null;
                    if (ReferenceEquals(
                            remoteNpcVisualTail?.Session,
                            exactSession))
                    {
                        remoteNpcVisualTail = null;
                    }

                    ObservedControlLease participationLease =
                        exactSession.ParticipationControlLease;
                    exactSession.ParticipationControlLease = null;
                    exactSession.MovementPresentation = null;
                    exactSession.IsParticipating = false;
                    exactSession.JoinWalkStarted = false;
                    exactSession.MirrorsLocalExecution = false;
                    ReleaseControlLeaseSafely(
                        participationLease,
                        hooks);
                }

                if (!local.MirroredCompletionNotified)
                {
                    local.MirroredCompletionNotified = true;
                    try
                    {
                        hooks?.NotifyDialogueOriginFinished?.Invoke(local);
                    }
                    catch (Exception ex)
                    {
                        ReportPresentationFailure(hooks, ex);
                    }
                }

                ReleaseControlLeaseSafely(
                    exactLease,
                    hooks,
                    exactRetiringEngine: local);
                if (ReferenceEquals(
                        local.RemoteExecutionControlLease,
                        exactLease))
                {
                    local.RemoteExecutionControlLease = null;
                }
                if (exactLease == null && deferredRestoreLease != null)
                {
                    RestoreDeferredControlLeaseAfterEngineFinish(
                        local,
                        deferredRestoreLease,
                        hooks);
                }
                if (local.SuppressCompletionBroadcast)
                {
                    local.CompletionSent = true;
                    localSyncedCutscenes.Remove(local);
                }
                return true;
            }
        }

        /// <summary>
        /// Routes the exact native completion callback through actor admission,
        /// captured-world validation, remote terminal cleanup and post-scope
        /// promotion. A stale world is definite native termination, not a
        /// retryable actor-scope failure.
        /// </summary>
        internal static MirroredFlowScriptCompletionDisposition
            DispatchMirroredFlowScriptEngineFinished(
                LocalSyncedCutscene local,
                string scriptName,
                RemoteCutscenePresentationHooks hooks)
        {
            if (!IsExactMirroredEngine(local, scriptName))
                return MirroredFlowScriptCompletionDisposition.Ignored;

            if (!IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                RetireDefinitelyEndedMirroredEngine(
                    local,
                    hooks,
                    allowDialogueEffect: false);
                TryPromoteEligibleRemoteCutscene(hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterWorldChange;
            }

            CSteamID senderID = new CSteamID(local.RemoteActor.SteamId);
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID) ||
                !IsRemoteCutsceneActorCurrent(local.RemoteActor))
            {
                RetireDefinitelyEndedMirroredEngine(
                    local,
                    hooks,
                    preserveCurrentLocalCompletion: true);
                TryPromoteEligibleRemoteCutscene(hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterActorAdmissionEnded;
            }

            if (!local.RemoteActor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure failure))
            {
                if (failure == CharacterHandleFailure.ActorContextMismatch &&
                    IsRemoteCutsceneActorCurrent(local.RemoteActor))
                {
                    RetainDeferredMirroredEngineCompletion(
                        local,
                        scriptName);
                    return MirroredFlowScriptCompletionDisposition
                        .DeferredForActorScope;
                }

                RetireDefinitelyEndedMirroredEngine(
                    local,
                    hooks,
                    preserveCurrentLocalCompletion: true);
                TryPromoteEligibleRemoteCutscene(hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterActorAdmissionEnded;
            }

            bool completed;
            try
            {
                using (actorScope)
                {
                    completed = CompleteMirroredRemoteCutsceneEngine(
                        local,
                        scriptName,
                        hooks);
                }
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                RetireDefinitelyEndedMirroredEngine(
                    local,
                    hooks,
                    allowDialogueEffect: false);
                completed = false;
            }
            finally
            {
                TryPromoteEligibleRemoteCutscene(hooks);
            }

            if (completed)
                return MirroredFlowScriptCompletionDisposition.Completed;

            if (!IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                RetireDefinitelyEndedMirroredEngine(local, hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterWorldChange;
            }

            RetireDefinitelyEndedMirroredEngine(
                local,
                hooks,
                preserveCurrentLocalCompletion: true);
            return MirroredFlowScriptCompletionDisposition
                .RetiredAfterActorAdmissionEnded;
        }

        private static bool IsExactMirroredEngine(
            LocalSyncedCutscene local,
            string scriptName)
        {
            return local != null &&
                   localSyncedCutscenes.Contains(local) &&
                   local.MirrorsRemoteExecution &&
                   local.RemoteExecutionProtectionActive &&
                   !local.RemoteExecutionFinished &&
                   local.RemoteActor != null &&
                   string.Equals(
                       local.ScriptName,
                       scriptName ?? local.ScriptName,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static void RetainDeferredMirroredEngineCompletion(
            LocalSyncedCutscene local,
            string scriptName)
        {
            if (local == null)
                return;

            if (!local.PendingRemoteEngineCompletion)
            {
                local.PendingRemoteEngineCompletionStartedAt =
                    Time.realtimeSinceStartup;
                local.PendingRemoteEngineCompletionAttempts = 0;
            }
            local.PendingRemoteEngineCompletion = true;
            local.PendingRemoteEngineCompletionPostScopeRetry = true;
            local.PendingRemoteEngineCompletionScriptName =
                scriptName ?? local.ScriptName;
            if (local.PendingRemoteEngineCompletionAttempts < int.MaxValue)
                local.PendingRemoteEngineCompletionAttempts++;
            local.PendingRemoteEngineTerminalCleanup =
                HasPendingRemoteEngineCompletionExpired(local);
        }

        private static bool HasPendingRemoteEngineCompletionExpired(
            LocalSyncedCutscene localCutscene)
        {
            if (localCutscene == null ||
                !localCutscene.PendingRemoteEngineCompletion)
            {
                return false;
            }

            bool attemptsExhausted =
                localCutscene.PendingRemoteEngineCompletionAttempts >=
                    MAX_REMOTE_ENGINE_COMPLETION_RETRIES;
            bool deadlineExpired =
                localCutscene.PendingRemoteEngineCompletionStartedAt > 0f &&
                Time.realtimeSinceStartup -
                    localCutscene.PendingRemoteEngineCompletionStartedAt >=
                    REMOTE_ENGINE_COMPLETION_RETRY_SECONDS;
            return attemptsExhausted || deadlineExpired;
        }

        internal static MirroredFlowScriptCompletionDisposition
            RetryPendingMirroredFlowScriptCompletion(
                LocalSyncedCutscene local,
                RemoteCutscenePresentationHooks hooks)
        {
            if (local == null || !local.PendingRemoteEngineCompletion ||
                local.RemoteExecutionFinished)
            {
                return MirroredFlowScriptCompletionDisposition.Ignored;
            }

            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure _))
            {
                try
                {
                    hooks?.RequestPostScopeCompletionDrain?.Invoke();
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }
                return MirroredFlowScriptCompletionDisposition
                    .DeferredForActorScope;
            }

            string scriptName =
                local.PendingRemoteEngineCompletionScriptName ??
                local.ScriptName;
            if (local.PendingRemoteEngineTerminalCleanup ||
                HasPendingRemoteEngineCompletionExpired(local))
            {
                TerminalizePendingMirroredEngineCompletion(
                    local,
                    hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterActorAdmissionEnded;
            }

            try
            {
                MirroredFlowScriptCompletionDisposition disposition =
                    DispatchMirroredFlowScriptEngineFinished(
                        local,
                        scriptName,
                        hooks);
                if (disposition ==
                    MirroredFlowScriptCompletionDisposition
                        .DeferredForActorScope)
                {
                    hooks?.RequestPostScopeCompletionDrain?.Invoke();
                }
                return disposition;
            }
            catch (Exception ex)
            {
                local.PendingRemoteEngineTerminalCleanup = true;
                ReportPresentationFailure(hooks, ex);
                return MirroredFlowScriptCompletionDisposition
                    .DeferredForActorScope;
            }
        }

        internal static void TerminalizePendingMirroredEngineCompletion(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null ||
                !local.PendingRemoteEngineCompletion ||
                CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure _))
            {
                return;
            }

            // Pending is reachable only after the exact finish delegate was
            // invoked. The bounded terminal path suppresses actor-owned success
            // effects but still releases the exact engine/session/lease state.
            local.PresentationAborted = true;
            RetireDefinitelyEndedMirroredEngine(
                local,
                hooks,
                allowDialogueEffect: false);
            TryPromoteEligibleRemoteCutscene(hooks);
        }

        private static void RetireDefinitelyEndedMirroredEngine(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks,
            bool preserveCurrentLocalCompletion = false,
            bool allowDialogueEffect = true)
        {
            if (local == null)
                return;

            bool keepLocalCompletion = preserveCurrentLocalCompletion &&
                !local.SuppressCompletionBroadcast &&
                IsLocalCompletionWorldAndActorCurrent(local, hooks);
            bool completionWasAlreadySent = local.CompletionSent;

            // This native callback is one-shot evidence that the engine ended.
            // Clear every exact guard/resource before attempting cleanup hooks;
            // no old-world gameplay, camera, movement or campaign effects run.
            local.RemoteExecutionFinished = true;
            local.PendingRemoteEngineCompletion = false;
            local.PendingRemoteEngineCompletionPostScopeRetry = false;
            local.PendingRemoteEngineCompletionScriptName = null;
            local.PendingRemoteEngineCompletionAttempts = 0;
            local.PendingRemoteEngineCompletionStartedAt = 0f;
            local.PendingRemoteEngineTerminalCleanup = false;
            local.CompletionSent = completionWasAlreadySent ||
                                   !keepLocalCompletion;
            local.VisualTailActive = false;
            local.RemoteExecutionProtectionActive = false;
            LocalNativeFlowUiToken[] localUiTokens =
                local.LocalNativeFlowUiTokens.ToArray();
            foreach (LocalNativeFlowUiToken token in localUiTokens)
                RemoveLocalNativeFlowUiToken(token);

            ObservedControlLease engineLease =
                local.RemoteExecutionControlLease;
            ObservedControlLease deferredRestoreLease =
                local.DeferredControlRestoreLease;
            RemoteCutsceneSession exactSession = local.RemoteSession;
            local.RemoteSession = null;
            if (exactSession != null)
            {
                ReleaseRemoteCutsceneSession(exactSession);
                if (ReferenceEquals(remoteCutsceneSession, exactSession))
                    remoteCutsceneSession = null;
                if (ReferenceEquals(remoteNpcVisualTail?.Session, exactSession))
                    remoteNpcVisualTail = null;

                ObservedControlLease participationLease =
                    exactSession.ParticipationControlLease;
                exactSession.ParticipationControlLease = null;
                exactSession.MovementPresentation = null;
                exactSession.IsParticipating = false;
                exactSession.JoinWalkStarted = false;
                exactSession.MirrorsLocalExecution = false;
                if (!ReferenceEquals(participationLease, engineLease))
                    ReleaseControlLeaseSafely(participationLease, hooks);
            }

            if (!keepLocalCompletion)
                localSyncedCutscenes.Remove(local);
            ReleaseControlLeaseSafely(
                engineLease,
                hooks,
                exactRetiringEngine: local);
            if (ReferenceEquals(
                    local.RemoteExecutionControlLease,
                    engineLease))
            {
                local.RemoteExecutionControlLease = null;
            }
            if (engineLease == null && deferredRestoreLease != null)
            {
                RestoreDeferredControlLeaseAfterEngineFinish(
                    local,
                    deferredRestoreLease,
                    hooks);
            }

            if (!allowDialogueEffect ||
                !IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration) ||
                local.MirroredCompletionNotified ||
                local.MirroredDialogueLifetime?.OriginatingRecord == null ||
                !IsRemoteCutsceneActorCurrent(local.RemoteActor))
            {
                return;
            }

            if (!local.RemoteActor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure _))
            {
                return;
            }

            using (actorScope)
            {
                local.MirroredCompletionNotified = true;
                try
                {
                    hooks?.NotifyDialogueOriginFinished?.Invoke(local);
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }
            }
        }

        /// <summary>
        /// Shared wrapper for ordinary local callbacks and generic native
        /// completion dispatch. The remote engine is retired under its remote
        /// actor; coalesced local completion and the original game callback are
        /// separately run once under the captured local actor and world.
        /// </summary>
        internal static MirroredFlowScriptCompletionDisposition
            DispatchLocalFlowScriptFinished(
                LocalSyncedCutscene local,
                string scriptName,
                RemoteCutscenePresentationHooks hooks,
                CustomFlowScript.OnFinishedDelegate originalCallback)
        {
            if (local == null || local.LocalEngineCompletionCallbackConsumed)
            {
                return local?.PendingLocalCompletionCallback != null
                    ? MirroredFlowScriptCompletionDisposition
                        .DeferredForActorScope
                    : MirroredFlowScriptCompletionDisposition.Ignored;
            }

            local.LocalEngineCompletionCallbackConsumed = true;
            string exactScriptName = scriptName ?? local.ScriptName;
            MirroredFlowScriptCompletionDisposition disposition =
                MirroredFlowScriptCompletionDisposition.Completed;
            if (local.MirrorsRemoteExecution)
            {
                disposition =
                    DispatchMirroredFlowScriptEngineFinished(
                        local,
                        exactScriptName,
                        hooks);
                if (disposition ==
                        MirroredFlowScriptCompletionDisposition
                            .RetiredAfterWorldChange ||
                    disposition ==
                        MirroredFlowScriptCompletionDisposition.Ignored)
                {
                    return disposition;
                }
            }
            else if (!IsRemoteCutsceneWorldCurrent(
                         local.WorldNamespace,
                         local.WorldGeneration))
            {
                RetireStaleLocalEngine(local, hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterWorldChange;
            }
            else if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                RetireStaleLocalEngine(local, hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterActorAdmissionEnded;
            }

            if (local.MirrorsRemoteExecution &&
                !local.SuppressCompletionBroadcast &&
                !IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                RetireDefinitelyEndedMirroredEngine(local, hooks);
                return MirroredFlowScriptCompletionDisposition
                    .RetiredAfterWorldChange;
            }

            if ((local.MirrorsRemoteExecution &&
                 !local.SuppressCompletionBroadcast) ||
                !local.MirrorsRemoteExecution ||
                originalCallback != null)
            {
                CustomFlowScript.OnFinishedDelegate exactLocalCallback =
                    completedScript =>
                    {
                        try
                        {
                            if (!IsLocalCompletionWorldAndActorCurrent(
                                    local,
                                    hooks))
                            {
                                RetireStaleLocalEngine(local, hooks);
                                return;
                            }

                            if (local.MirrorsRemoteExecution &&
                                !local.SuppressCompletionBroadcast)
                            {
                                CompleteCoalescedLocalEngine(
                                    local,
                                    hooks);
                            }
                            else if (!local.MirrorsRemoteExecution)
                            {
                                CompleteOrdinaryLocalFlowScript(
                                    local,
                                    hooks,
                                    "FlowScript finished");
                            }
                        }
                        finally
                        {
                            if (originalCallback != null &&
                                IsLocalCompletionWorldAndActorCurrent(
                                    local,
                                    hooks))
                            {
                                originalCallback(completedScript);
                            }
                        }
                    };

                if (!QueueOrInvokeLocalCompletionCallback(
                        local,
                        exactLocalCallback,
                        exactScriptName,
                        hooks))
                {
                    return MirroredFlowScriptCompletionDisposition
                        .DeferredForActorScope;
                }
            }

            if (local.MirrorsRemoteExecution &&
                !local.SuppressCompletionBroadcast)
            {
                FinalizeCoalescedLocalEngine(local);
            }
            else if (!local.MirrorsRemoteExecution &&
                local.CompletionSent && !local.VisualTailActive)
            {
                localSyncedCutscenes.Remove(local);
            }

            return disposition;
        }

        internal static MirroredFlowScriptCompletionDisposition
            DispatchPromotedNativeFlowFinished(
                LocalSyncedCutscene local,
                string scriptName,
                RemoteCutscenePresentationHooks hooks,
                CustomFlowScript.OnFinishedDelegate originalCallback = null)
        {
            return DispatchLocalFlowScriptFinished(
                local,
                scriptName ?? local?.ScriptName,
                hooks,
                originalCallback);
        }

        internal static void WrapLocalFlowScriptFinishedCallback(
            LocalSyncedCutscene local,
            ref CustomFlowScript.OnFinishedDelegate onFinished,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null)
                return;

            CustomFlowScript.OnFinishedDelegate original = onFinished;
            bool originalInvoked = false;
            onFinished = scriptName =>
            {
                CustomFlowScript.OnFinishedDelegate exactOriginal =
                    originalInvoked || original == null
                        ? null
                        : exactScript =>
                        {
                            originalInvoked = true;
                            original(exactScript);
                        };
                DispatchLocalFlowScriptFinished(
                    local,
                    scriptName,
                    hooks,
                    exactOriginal);
            };
        }

        internal static bool QueueOrInvokeLocalCompletionCallback(
            LocalSyncedCutscene local,
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName,
            RemoteCutscenePresentationHooks hooks,
            bool presentationOnly = false)
        {
            if (local == null || callback == null)
                return false;

            if (local.PendingLocalCompletionCallback != null)
            {
                if (!presentationOnly &&
                    local.PendingLocalCompletionIsPresentationOnly)
                {
                    ClearPendingLocalCompletionCallback(local);
                }
                else if (presentationOnly &&
                         !local.PendingLocalCompletionIsPresentationOnly)
                {
                    // A terminal native callback owns the original delegate;
                    // later controls-return signals cannot replace it.
                    return false;
                }
            }

            if (TryInvokeCapturedLocalCompletionCallback(
                    local,
                    callback,
                    scriptName,
                    hooks,
                    out CharacterHandleFailure _,
                    out bool retryAfterAmbientScope))
            {
                if (local.PendingLocalCompletionIsPresentationOnly)
                    ClearPendingLocalCompletionCallback(local);
                return true;
            }

            if (!IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                if (presentationOnly)
                    ClearPendingLocalCompletionCallback(local);
                else
                    RetireStaleLocalEngine(local, hooks);
                return false;
            }

            QueueLocalCompletionCallback(
                local,
                callback,
                scriptName,
                retryAfterAmbientScope,
                hooks,
                presentationOnly);
            return false;
        }

        /// <summary>
        /// Completes only the local presentation after controls return. This
        /// callback is explicitly marked replaceable so a later definitive
        /// native finish can merge its exact original delegate into the same
        /// actor-scoped queue slot without retiring an indeterminate engine.
        /// </summary>
        internal static bool DispatchLocalPresentationRestored(
            LocalSyncedCutscene local,
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null || local.CompletionSent ||
                (local.MirrorsRemoteExecution &&
                 local.SuppressCompletionBroadcast))
            {
                return false;
            }

            CustomFlowScript.OnFinishedDelegate presentation = _ =>
            {
                if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
                {
                    // Controls-return is replaceable presentation work, not
                    // proof that a protected native mirror has terminated.
                    ClearPendingLocalCompletionCallback(local);
                    return;
                }

                if (local.MirrorsRemoteExecution)
                {
                    CompleteCoalescedLocalEngine(local, hooks);
                    FinalizeCoalescedLocalEngine(local);
                }
                else
                {
                    CompleteOrdinaryLocalFlowScript(
                        local,
                        hooks,
                        reason ?? "presentation restored",
                        presentationOnly: true);
                }
            };

            bool completedImmediately = QueueOrInvokeLocalCompletionCallback(
                local,
                presentation,
                local.ScriptName,
                hooks,
                presentationOnly: true);
            if (!completedImmediately)
            {
                try
                {
                    hooks?.RequestPostScopeCompletionDrain?.Invoke();
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }
            }
            return completedImmediately;
        }

        /// <summary>
        /// Production outer finalizer for a local cutscene record. Keep the
        /// record registered while its actor-scoped presentation callback is
        /// deferred so the real post-scope drain can still reach it.
        /// </summary>
        internal static bool FinalizeLocalSyncedCutscene(
            LocalSyncedCutscene local,
            string reason,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null || local.CompletionSent)
                return false;

            if (!local.SuppressCompletionBroadcast)
            {
                bool completed = DispatchLocalPresentationRestored(
                    local,
                    reason,
                    hooks);
                if (local.PendingLocalCompletionCallback != null)
                    return false;

                local.VisualTailActive = false;
                if (!local.RemoteExecutionProtectionActive)
                    localSyncedCutscenes.Remove(local);
                return completed;
            }

            local.CompletionSent = true;
            local.VisualTailActive = false;
            if (local.MirrorsRemoteExecution &&
                !local.MirroredCompletionNotified)
            {
                local.MirroredCompletionNotified = true;
                try
                {
                    hooks?.NotifyDialogueOriginFinished?.Invoke(local);
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }
            }

            if (!local.RemoteExecutionProtectionActive)
                localSyncedCutscenes.Remove(local);
            return true;
        }

        private static bool CompleteCoalescedLocalEngine(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null || local.CompletionSent ||
                !local.MirrorsRemoteExecution ||
                local.SuppressCompletionBroadcast ||
                !localSyncedCutscenes.Contains(local) ||
                !IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                return false;
            }

            local.CompletionSent = true;
            local.CompletionRequestedAt = Time.realtimeSinceStartup;
            local.CompletionReason = "coalesced local FlowScript finished";
            bool actorsMoving = false;
            try
            {
                actorsMoving =
                    hooks?.AreLocalCutsceneActorsMoving?.Invoke() == true;
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
                return false;

            local.VisualTailActive = actorsMoving;
            local.CompletionSettledAt = 0f;

            InvokeLocalCompletionEffectSafely(
                () => hooks?.ApplyLocalCompletionFacing?.Invoke(local),
                hooks);
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
                return false;

            bool grantConfirmed = false;
            try
            {
                if (hooks?.EnsureLocalPersonalItemGrantAllocation != null)
                {
                    hooks.EnsureLocalPersonalItemGrantAllocation(
                        local.ScriptName);
                    grantConfirmed = true;
                }
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            if (!grantConfirmed ||
                !IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                return false;
            }

            InvokeLocalCompletionEffectSafely(
                () => hooks?.SendLocalCutsceneComplete?.Invoke(local),
                hooks);
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
                return false;

            try
            {
                hooks?.LogLocalCompletion?.Invoke(
                    "[CutsceneSync] Coalesced local FlowScript \"" +
                    local.ScriptName +
                    "\" completed under its captured local actor");
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            return true;
        }

        private static bool CompleteOrdinaryLocalFlowScript(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks,
            string reason,
            bool presentationOnly = false)
        {
            if (local == null || local.CompletionSent ||
                local.MirrorsRemoteExecution ||
                !localSyncedCutscenes.Contains(local) ||
                !IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                return false;
            }

            bool actorsMoving = false;
            try
            {
                actorsMoving =
                    hooks?.AreLocalCutsceneActorsMoving?.Invoke() == true;
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                if (!presentationOnly)
                    RetireStaleLocalEngine(local, hooks);
                return false;
            }

            if (actorsMoving && local.CompletionRequestedAt <= 0f)
            {
                local.CompletionRequestedAt = Time.realtimeSinceStartup;
                local.CompletionReason = reason ?? "completion requested";
                local.CompletionSettledAt = 0f;
            }
            local.VisualTailActive = actorsMoving;
            local.CompletionSent = true;

            try
            {
                hooks?.ApplyLocalCompletionFacing?.Invoke(local);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                if (!presentationOnly)
                    RetireStaleLocalEngine(local, hooks);
                return false;
            }

            bool grantConfirmed = false;
            try
            {
                if (hooks?.EnsureLocalPersonalItemGrantAllocation != null)
                {
                    hooks.EnsureLocalPersonalItemGrantAllocation(
                        local.ScriptName);
                    grantConfirmed = true;
                }
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            if (!grantConfirmed ||
                !IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                if (!IsLocalCompletionWorldAndActorCurrent(local, hooks) &&
                    !presentationOnly)
                    RetireStaleLocalEngine(local, hooks);
                else if (!presentationOnly && !actorsMoving)
                    localSyncedCutscenes.Remove(local);
                return false;
            }

            try
            {
                hooks?.SendLocalCutsceneComplete?.Invoke(local);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
            if (!IsLocalCompletionWorldAndActorCurrent(local, hooks))
            {
                if (!presentationOnly)
                    RetireStaleLocalEngine(local, hooks);
                return false;
            }

            try
            {
                hooks?.LogLocalCompletion?.Invoke(
                    "[CutsceneSync] Local FlowScript \"" +
                    local.ScriptName + "\" completed (" +
                    (reason ?? "FlowScript finished") + ")");
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }

            if (!actorsMoving && !local.RemoteExecutionProtectionActive)
                localSyncedCutscenes.Remove(local);
            return true;
        }

        private static bool IsLocalCompletionWorldAndActorCurrent(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null ||
                !IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration) ||
                local.LocalCompletionActor == null)
            {
                return false;
            }

            try
            {
                bool actorCurrent =
                    hooks?.IsLocalCompletionActorCurrent?.Invoke(
                        local.LocalCompletionActor) == true;
                return actorCurrent &&
                       IsRemoteCutsceneWorldCurrent(
                           local.WorldNamespace,
                           local.WorldGeneration);
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
                return false;
            }
        }

        private static void InvokeLocalCompletionEffectSafely(
            Action effect,
            RemoteCutscenePresentationHooks hooks)
        {
            try
            {
                effect?.Invoke();
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static bool TryInvokeCapturedLocalCompletionCallback(
            LocalSyncedCutscene local,
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName,
            RemoteCutscenePresentationHooks hooks,
            out CharacterHandleFailure failure,
            out bool retryAfterAmbientScope)
        {
            failure = CharacterHandleFailure.None;
            retryAfterAmbientScope = false;
            if (local == null || callback == null ||
                !IsRemoteCutsceneWorldCurrent(
                    local.WorldNamespace,
                    local.WorldGeneration))
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            CharacterActorContext actor = local.LocalCompletionActor;
            if (actor == null ||
                hooks?.IsLocalCompletionActorCurrent?.Invoke(actor) != true)
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle current,
                    out CharacterHandleFailure currentFailure))
            {
                if (current.SteamId != actor.SteamId)
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    retryAfterAmbientScope = true;
                    return false;
                }
            }
            else if (currentFailure != CharacterHandleFailure.None &&
                     currentFailure != CharacterHandleFailure.MissingActorContext)
            {
                failure = currentFailure;
                return false;
            }

            if (!actor.TryEnter(
                    out CharacterActorScope localScope,
                    out failure))
            {
                retryAfterAmbientScope =
                    failure == CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            using (localScope)
            {
                if (!IsRemoteCutsceneWorldCurrent(
                        local.WorldNamespace,
                        local.WorldGeneration) ||
                    hooks?.IsLocalCompletionActorCurrent?.Invoke(actor) != true)
                {
                    failure = CharacterHandleFailure.AdmissionChanged;
                    return false;
                }

                try
                {
                    callback(scriptName);
                }
                catch (Exception ex)
                {
                    ReportPresentationFailure(hooks, ex);
                }

                return true;
            }
        }

        private static void QueueLocalCompletionCallback(
            LocalSyncedCutscene local,
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName,
            bool retryAfterAmbientScope,
            RemoteCutscenePresentationHooks hooks,
            bool presentationOnly)
        {
            if (local == null || callback == null)
            {
                return;
            }

            if (local.PendingLocalCompletionCallback != null)
            {
                if (!presentationOnly &&
                    local.PendingLocalCompletionIsPresentationOnly)
                {
                    ClearPendingLocalCompletionCallback(local);
                }
                else
                {
                    return;
                }
            }

            local.PendingLocalCompletionCallback = callback;
            local.PendingLocalCompletionScriptName = scriptName;
            local.PendingLocalCompletionIsPresentationOnly =
                presentationOnly;
            local.PendingLocalCompletionAttempts = 1;
            local.PendingLocalCompletionStartedAt =
                Time.realtimeSinceStartup;
            local.PendingLocalCompletionTerminalDrop =
                !retryAfterAmbientScope;
            if (!localSyncedCutscenes.Contains(local))
                localSyncedCutscenes.Add(local);
            try
            {
                hooks?.LogLocalCompletion?.Invoke(
                    "[CutsceneSync] Deferred a local completion callback " +
                    "until the captured local actor scope is available");
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }
        }

        private static void ClearPendingLocalCompletionCallback(
            LocalSyncedCutscene local)
        {
            if (local == null)
                return;
            local.PendingLocalCompletionCallback = null;
            local.PendingLocalCompletionScriptName = null;
            local.PendingLocalCompletionIsPresentationOnly = false;
            local.PendingLocalCompletionAttempts = 0;
            local.PendingLocalCompletionStartedAt = 0f;
            local.PendingLocalCompletionTerminalDrop = false;
        }

        internal static int DrainPendingLocalFlowScriptCompletionCallbacks(
            RemoteCutscenePresentationHooks hooks)
        {
            int invoked = 0;
            LocalSyncedCutscene[] snapshot =
                localSyncedCutscenes.ToArray();
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                LocalSyncedCutscene local = snapshot[i];
                CustomFlowScript.OnFinishedDelegate callback =
                    local.PendingLocalCompletionCallback;
                if (callback == null)
                    continue;

                string scriptName =
                    local.PendingLocalCompletionScriptName ?? local.ScriptName;
                if (local.PendingLocalCompletionTerminalDrop ||
                    IsPendingLocalFlowScriptCompletionExpired(local) ||
                    !IsRemoteCutsceneWorldCurrent(
                        local.WorldNamespace,
                        local.WorldGeneration))
                {
                    DropPendingLocalFlowScriptCompletion(local, hooks);
                    continue;
                }

                local.PendingLocalCompletionCallback = null;
                local.PendingLocalCompletionScriptName = null;
                bool presentationOnly =
                    local.PendingLocalCompletionIsPresentationOnly;
                local.PendingLocalCompletionIsPresentationOnly = false;
                if (!TryInvokeCapturedLocalCompletionCallback(
                        local,
                        callback,
                        scriptName,
                        hooks,
                        out CharacterHandleFailure _,
                        out bool retryAfterAmbientScope))
                {
                    local.PendingLocalCompletionCallback = callback;
                    local.PendingLocalCompletionScriptName = scriptName;
                    local.PendingLocalCompletionIsPresentationOnly =
                        presentationOnly;
                    if (local.PendingLocalCompletionAttempts < int.MaxValue)
                        local.PendingLocalCompletionAttempts++;
                    local.PendingLocalCompletionTerminalDrop =
                        !retryAfterAmbientScope ||
                        IsPendingLocalFlowScriptCompletionExpired(local);
                    continue;
                }

                local.PendingLocalCompletionAttempts = 0;
                local.PendingLocalCompletionStartedAt = 0f;
                local.PendingLocalCompletionTerminalDrop = false;
                invoked++;
                FinalizeCoalescedLocalEngine(local);
            }

            return invoked;
        }

        internal static bool HasPendingLocalFlowScriptCompletionCallbacks()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                if (localSyncedCutscenes[i]
                        .PendingLocalCompletionCallback != null)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPendingLocalFlowScriptCompletionExpired(
            LocalSyncedCutscene local)
        {
            if (local == null ||
                local.PendingLocalCompletionCallback == null)
            {
                return false;
            }

            return local.PendingLocalCompletionAttempts >=
                       MAX_LOCAL_COMPLETION_CALLBACK_RETRIES ||
                   (local.PendingLocalCompletionStartedAt > 0f &&
                    Time.realtimeSinceStartup -
                        local.PendingLocalCompletionStartedAt >=
                        LOCAL_COMPLETION_CALLBACK_RETRY_SECONDS);
        }

        private static void DropPendingLocalFlowScriptCompletion(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null)
                return;
            bool presentationOnly =
                local.PendingLocalCompletionIsPresentationOnly;
            local.PendingLocalCompletionCallback = null;
            local.PendingLocalCompletionScriptName = null;
            local.PendingLocalCompletionIsPresentationOnly = false;
            local.PendingLocalCompletionAttempts = 0;
            local.PendingLocalCompletionStartedAt = 0f;
            local.PendingLocalCompletionTerminalDrop = false;
            if (presentationOnly)
                return;

            local.CompletionSent = true;
            local.VisualTailActive = false;
            local.RemoteExecutionProtectionActive = false;
            ObservedControlLease exactLease =
                local.RemoteExecutionControlLease;
            local.RemoteExecutionControlLease = null;
            ReleaseControlLeaseSafely(exactLease, hooks);
            localSyncedCutscenes.Remove(local);
        }

        private static void FinalizeCoalescedLocalEngine(
            LocalSyncedCutscene local)
        {
            if (local == null || !local.CompletionSent ||
                local.VisualTailActive ||
                local.RemoteExecutionProtectionActive ||
                local.PendingLocalCompletionCallback != null)
            {
                return;
            }
            localSyncedCutscenes.Remove(local);
        }

        private static void RetireStaleLocalEngine(
            LocalSyncedCutscene local,
            RemoteCutscenePresentationHooks hooks)
        {
            if (local == null)
                return;

            if (local.MirrorsRemoteExecution)
            {
                RetireDefinitelyEndedMirroredEngine(local, hooks);
                return;
            }

            local.CompletionSent = true;
            local.VisualTailActive = false;
            local.PendingLocalCompletionCallback = null;
            local.PendingLocalCompletionScriptName = null;
            local.PendingLocalCompletionIsPresentationOnly = false;
            local.PendingLocalCompletionAttempts = 0;
            local.PendingLocalCompletionStartedAt = 0f;
            local.PendingLocalCompletionTerminalDrop = false;
            localSyncedCutscenes.Remove(local);
        }

        /// <summary>
        /// True while this machine runs a scene it started and shares with the
        /// other players (a run it numbered and has not finished), not its copy
        /// of another player's scene.
        /// </summary>
        internal static bool IsRunningOwnSharedCutscene()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (local != null && !local.CompletionSent &&
                    !local.MirrorsRemoteExecution && local.RunId != 0)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool HasActiveLocalCutscenePresentation()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.CompletionSent ||
                    RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool HasProtectedLocalCutscenePresentationFor(
            object exactDialogueRecord)
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                bool nativeEngineProtected =
                    RetainedCutsceneEngineProtection.IsNativeEngineProtected(
                        local.MirrorsRemoteExecution,
                        local.RemoteExecutionProtectionActive,
                        local.RemoteSession);
                if (local.CompletionSent && !nativeEngineProtected)
                    continue;

                if (exactDialogueRecord != null &&
                    local.MirrorsRemoteExecution &&
                    nativeEngineProtected &&
                    ReferenceEquals(
                        local.MirroredDialogueLifetime?.OriginatingRecord,
                        exactDialogueRecord))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        internal static bool IsCurrentRemoteNpcVisualTailAuthority =>
            IsRemoteNpcVisualTailCurrent(
                remoteNpcVisualTail,
                Time.realtimeSinceStartup,
                RemotePresentationTailTimeoutSeconds);

        internal static bool IsRemoteNpcVisualAuthority(
            CSteamID senderID)
        {
            RemoteCutsceneSession selected = remoteCutsceneSession;
            if (selected != null &&
                !selected.MirrorsLocalExecution &&
                selected.SenderID == senderID &&
                !selected.NeedsActivation &&
                selected.HasScope &&
                Time.realtimeSinceStartup - selected.StartedAt <=
                    RemotePresentationSessionTimeoutSeconds &&
                IsSelectedRemoteCutsceneCurrent(selected))
            {
                return true;
            }

            RemoteNpcVisualTail tail = remoteNpcVisualTail;
            return tail != null && tail.SenderID == senderID &&
                   IsRemoteNpcVisualTailCurrent(
                       tail,
                       Time.realtimeSinceStartup,
                       RemotePresentationTailTimeoutSeconds);
        }
    }
}
