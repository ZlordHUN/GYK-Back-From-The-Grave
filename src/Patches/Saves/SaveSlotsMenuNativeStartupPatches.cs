using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Captures the exact original StartPlayingGame admission before the
    /// existing CharacterLoad prefix, then seals it only after that prefix has
    /// completed successfully. Async callbacks keep the manager's private
    /// receipt rather than consulting current globals for new authority.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotsMenuGUI), "StartPlayingGame")]
    internal static class SaveSlotsMenuNativeStartupPatches
    {
        private sealed class StartCallState
        {
            internal readonly bool RequiresTypedStartup;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object WorldRoot;
            internal readonly JoinerProfileManager Owner;
            internal readonly object Entry;
            internal object Receipt;
            internal IDisposable Scope;
            private int disposed;

            internal StartCallState(bool requiresTypedStartup, MainGame game,
                GameSave save, SaveSlotData slot, object worldRoot,
                JoinerProfileManager owner, object entry)
            {
                RequiresTypedStartup = requiresTypedStartup;
                Game = game;
                Save = save;
                Slot = slot;
                WorldRoot = worldRoot;
                Owner = owner;
                Entry = entry;
            }

            internal bool IsOriginalNativeRootsCurrent() =>
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save);

            internal void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
                    return;
                if (Owner != null)
                {
                    if (Receipt != null)
                    {
                        // The native method's postfix ends only its ambient
                        // start-call scope. Its sealed receipt owns callbacks
                        // that may still be pending, and remains live after a
                        // successful tail for active-world enrollment.
                        if (Owner.IsRetiredNativeStartupReceipt(Receipt))
                            Owner.RetireNativeStartupReceipt(Receipt);
                    }
                    else if (Entry != null)
                        Owner.RetireNativeStartupEntry(Entry);
                }
                Scope?.Dispose();
                Scope = null;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        private static bool CaptureOriginalEntryPrefix(MethodBase __originalMethod,
            ref StartCallState __state, bool __runOriginal)
        {
            if (!__runOriginal) return true;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            object worldRoot = game?.world_root;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool lobbyWasInLobby = lobby?.IsInLobby == true;
            bool lobbyWasHost = lobby?.IsHost == true;
            bool onlineWasEnabled = online?.IsOnlineCoopEnabled == true;
            JoinerProfileManager owner = JoinerProfileManager.Instance;
            object entry = null;
            bool typed;
            bool suppressOriginal = false;
            bool hostStartupCandidate = lobbyWasInLobby && lobbyWasHost &&
                online != null && !onlineWasEnabled;
            bool captured = false;
            if (owner != null)
            {
                captured = owner.TryCaptureNativeStartupEntryAdmission(
                    __originalMethod, game, save, slot, worldRoot, lobby, online,
                    out typed, out entry, out suppressOriginal);
            }
            else
            {
                typed = LocalHostNativeReadCoordinator
                    .IsTypedCheckpointRequiredForExactSave(save);
                suppressOriginal = typed && hostStartupCandidate;
            }
            if (typed)
            {
                if (!captured && suppressOriginal)
                {
                    __state = new StartCallState(typed, game, save, slot,
                        worldRoot, owner, null);
                    return false;
                }
            }
            __state = new StartCallState(typed, game, save, slot,
                worldRoot, owner, entry);
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last - 1)]
        private static bool SealSuccessfulEntryPrefix(MethodBase __originalMethod,
            StartCallState __state, bool __runOriginal)
        {
            if (!__runOriginal) return false;
            if (__state == null)
            {
                // Do not adopt a typed save installed by an earlier callback
                // when this call has no captured entry identity.
                if (LocalHostNativeReadCoordinator
                        .IsTypedCheckpointRequiredForExactSave(MainGame.me?.save))
                {
                    CoopMod.Logger.LogError(
                        "[NativeStartup] Refused typed startup without an original entry snapshot.");
                    return false;
                }
                return true;
            }
            if (!__state.IsOriginalNativeRootsCurrent())
            {
                // Supersession belongs to the newer call. Suppress this old
                // method body without hiding or aborting the successor UI.
                CoopMod.Logger.LogInfo(
                    "[NativeStartup] Suppressed a StartPlayingGame call after its original native roots changed.");
                return false;
            }
            if (!__state.RequiresTypedStartup)
            {
                if (!LocalHostNativeReadCoordinator
                        .IsTypedCheckpointRequiredForExactSave(__state.Save))
                    return true;
                RefuseUnownedStartup(
                    "The source became typed after StartPlayingGame entry, without an original typed admission.");
                return false;
            }
            JoinerProfileManager owner = __state.Owner;
            if (owner == null || __state.Entry == null)
            {
                RefuseUnownedStartup(
                    "The typed multiplayer character load no longer has its original startup admission.");
                return false;
            }

            if (!NativeStartupRuntimeSchedulerContract
                    .HasRequiredNativeShapes(out string shapeError))
            {
                if (owner.IsNativeStartupEntryCurrent(__state.Entry))
                {
                    owner.RefuseNativeStartupEntry(__state.Entry, shapeError);
                }
                else
                    CoopMod.Logger.LogInfo(
                        "[NativeStartup] Scheduler shape check finished after its original admission was superseded.");
                return false;
            }

            if (!NativeStartupContinuationFencePatch
                    .SupportsCurrentNativeMethods(out string fenceError))
            {
                if (owner.IsNativeStartupEntryCurrent(__state.Entry))
                    owner.RefuseNativeStartupEntry(__state.Entry, fenceError);
                else
                    CoopMod.Logger.LogInfo(
                        "[NativeStartup] IL fence validation finished after its original admission was superseded.");
                return false;
            }

            if (!owner.TrySealNativeStartupReceipt(__state.Entry,
                    __originalMethod, out object receipt))
            {
                if (owner.IsNativeStartupEntryCurrent(__state.Entry))
                {
                    owner.RefuseNativeStartupEntry(__state.Entry,
                        "The native character install did not match its original typed startup admission.");
                }
                else
                    CoopMod.Logger.LogInfo(
                        "[NativeStartup] Suppressed an install whose original typed admission was superseded.");
                return false;
            }

            IDisposable scope = NativeStartupRuntimeCoordinator.EnterStartCall(
                owner, receipt, __originalMethod);
            if (scope == null)
            {
                owner.RetireNativeStartupReceipt(receipt);
                if (owner.IsNativeStartupEntryCurrent(__state.Entry))
                {
                    owner.RefuseNativeStartupEntry(__state.Entry,
                        "The exact startup continuation could not be retained.");
                }
                else
                    CoopMod.Logger.LogInfo(
                        "[NativeStartup] Could not retain an already superseded typed startup continuation.");
                return false;
            }
            __state.Receipt = receipt;
            __state.Scope = scope;
            return true;
        }

        [HarmonyPostfix]
        private static void StartPlayingGamePostfix(StartCallState __state) =>
            __state?.Dispose();

        [HarmonyFinalizer]
        private static Exception StartPlayingGameFinalizer(Exception __exception,
            StartCallState __state)
        {
            if (__exception != null && __state?.Receipt != null)
                __state.Owner?.RetireNativeStartupReceipt(__state.Receipt);
            __state?.Dispose();
            return __exception;
        }

        private static void RefuseUnownedStartup(string reason)
        {
            try
            {
                CoopMod.Logger.LogError("[NativeStartup] Refused typed startup: " + reason);
                CampaignSaveManifestPatches.ReportRefusal(
                    "starting the typed multiplayer character");
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogError("[NativeStartup] Refusal UI failed: " + ex.Message); }
                catch { }
            }
        }
    }

    [HarmonyPatch(typeof(EasySpriteCollectionManager), "EnsureAllAtlasesLoaded")]
    internal static class NativeStartupAtlasCallbackPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod,
            ref Action __0)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return true;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out MethodBase scopeMethod))
                return false;
            if (scopeMethod?.DeclaringType != typeof(SaveSlotsMenuGUI) ||
                scopeMethod.Name != "StartPlayingGame")
                return true;
            if (NativeStartupRuntimeSchedulerContract.TryWrapAtlasCallback(
                    (MethodInfo)__originalMethod, __0, owner, receipt,
                    out Delegate wrapped))
            {
                __0 = (Action)wrapped;
                return true;
            }
            owner.RetireNativeStartupReceipt(receipt);
            return false;
        }
    }

    [HarmonyPatch(typeof(LoadingGUI), nameof(LoadingGUI.Hide))]
    internal static class NativeStartupLoadingGuiHidePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod,
            ref IDisposable __state)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return true;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out MethodBase caller))
                return false;
            if (!NativeStartupRuntimeSchedulerContract.IsNativeStartupHelperCallsite(
                    caller, (MethodInfo)__originalMethod,
                    NativeStartupHelperKind.LoadingGuiHide))
                return !owner.IsTypedNativeStartupReceipt(receipt);
            object root = typeof(LoadingGUI).GetField("_me",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(null);
            if (root == null) return false;
            var token = new NativeStartupHelperToken(owner, receipt,
                (MethodInfo)__originalMethod,
                NativeStartupHelperKind.LoadingGuiHide, root);
            __state = NativeStartupRuntimeCoordinator.EnterHelper(owner,
                receipt, (MethodInfo)__originalMethod, token);
            return __state != null;
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameSave), nameof(GameSave.LateSaveFixer))]
    internal static class NativeStartupLateSaveFixerPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod,
            GameSave __instance, ref IDisposable __state)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return true;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out MethodBase caller))
                return false;
            if (!NativeStartupRuntimeSchedulerContract.IsNativeStartupHelperCallsite(
                    caller, (MethodInfo)__originalMethod,
                    NativeStartupHelperKind.LateSaveFixer))
                return !owner.IsTypedNativeStartupReceipt(receipt);
            var token = new NativeStartupHelperToken(owner, receipt,
                (MethodInfo)__originalMethod,
                NativeStartupHelperKind.LateSaveFixer, __instance);
            __state = NativeStartupRuntimeCoordinator.EnterHelper(owner,
                receipt, (MethodInfo)__originalMethod, token);
            return __state != null;
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(LoadingGUI), nameof(LoadingGUI.ShowBlackBackground))]
    internal static class NativeStartupBlackBackgroundPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(bool vis, bool animated)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return true;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out _))
                return false;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrentHelperToken(
                    out NativeStartupHelperToken token))
                return !owner.IsTypedNativeStartupReceipt(receipt);
            return token.Kind == NativeStartupHelperKind.BlackBackgroundHide &&
                ReferenceEquals(token.Owner, owner) &&
                ReferenceEquals(token.Receipt, receipt) && !vis && animated &&
                token.IsCurrent(true);
        }
    }

    [HarmonyPatch(typeof(NGUIExtensionMethods), nameof(NGUIExtensionMethods.ChangeAlpha))]
    internal static class NativeStartupHelperTweenCallbackPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod,
            object[] __args) => true;
    }

    [HarmonyPatch]
    internal static class NativeStartupConditionalCallbackPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            typeof(GJTimer).GetMethods(BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic)
                .Where(method => method.Name == "AddConditionalChecker" &&
                    method.ReturnType == typeof(GJTimer))
                .Where(method =>
                {
                    ParameterInfo[] parameters = method.GetParameters();
                    return parameters.Length == 3 &&
                        parameters[0].ParameterType == typeof(GJTimer.BoolDelegate) &&
                        parameters[1].ParameterType == typeof(GJTimer.VoidDelegate) &&
                        parameters[2].ParameterType == typeof(GJTimer.VoidDelegate);
                });

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod,
            object[] __args) => true;
    }

    [HarmonyPatch(typeof(Intro), nameof(Intro.ShowIntro),
        new[] { typeof(Action), typeof(bool), typeof(bool) })]
    internal static class NativeStartupIntroCallbackPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod,
            object[] __args)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return LogUnowned("no native startup frame", true);
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out MethodBase scopeMethod))
                return LogUnowned("startup frame has no current owner", false);
            if (!NativeStartupRuntimeSchedulerContract
                    .IsNativeStartupContinuationMethod(scopeMethod))
                return LogUnowned("ShowIntro is not called from the native startup continuation", true);
            if (owner.IsTypedNativeStartupReceipt(receipt) &&
                !owner.IsNativeStartupPreIntroReady(receipt))
            {
                owner.RetireNativeStartupReceipt(receipt);
                CoopMod.Logger.LogError(
                    "[NativeStartup] Refused the Intro barrier before the exact local typed player was initialized.");
                return false;
            }
            if (__args != null && __args.Length == 3 &&
                __args[0] is Action existingCallback &&
                NativeStartupRuntimeSchedulerContract.TryGetOwnedIntroCallback(
                    existingCallback, out JoinerProfileManager boundOwner,
                    out object boundReceipt, out _) &&
                ReferenceEquals(boundOwner, owner) &&
                ReferenceEquals(boundReceipt, receipt))
                return true;
            if (NativeStartupRuntimeSchedulerContract.TryWrapIntroCallback(
                    (MethodInfo)__originalMethod, __args, owner, receipt))
                return true;
            owner.RetireNativeStartupReceipt(receipt);
            return LogUnowned("intro callback could not be wrapped", false);
        }

        // Diagnostic (2026-12-02): why a joiner's intro callback was not taken over,
        // which decides whether it can show the intro at all.
        private static bool LogUnowned(string reason, bool result)
        {
            if (SteamLobbyManager.Instance?.IsInLobby == true)
                CoopMod.Logger.LogInfo("[NativeStartup] Intro callback not owned: " + reason);
            return result;
        }
    }

    /// <summary>
    /// Adds continuation fences inside the exact native startup callback
    /// methods. If a scheduler or SpawnPlayer prefix refuses/loses this receipt,
    /// the old callback returns before it executes later vanilla mutations.
    /// This is a call-site guard, not a copied replacement for game code.
    /// </summary>
    [HarmonyPatch]
    internal static class NativeStartupContinuationFencePatch
    {
        private static readonly ConcurrentDictionary<MethodBase, bool> Validation =
            new ConcurrentDictionary<MethodBase, bool>();
        private static readonly MethodInfo ContinueMethod =
            typeof(NativeStartupRuntimeSchedulerContract).GetMethod(
                "CanContinueAfterNativeStartupBoundary",
                BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo ContinuePrewarmMethod =
            typeof(NativeStartupPrewarmOwnership).GetMethod(
                "CanContinueCurrentUpdate",
                BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo PrewarmUpdateMethod =
            typeof(GameAwakenerEngine).GetMethod("Update",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
        private static readonly MethodInfo PrewarmRestoreMethod =
            typeof(SimplifiedObject).GetMethod("Restore",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);

        private static bool IsNativePrewarmRestore(MethodInfo called) =>
            called != null && PrewarmRestoreMethod != null &&
            called.Equals(PrewarmRestoreMethod) &&
            called.DeclaringType == typeof(SimplifiedObject) &&
            !called.IsStatic && called.GetParameters().Length == 0 &&
            called.ReturnType == typeof(UnityEngine.GameObject);

        private static IEnumerable<MethodBase> TargetMethods()
        {
            var seen = new HashSet<MethodBase>();
            MethodInfo start = typeof(SaveSlotsMenuGUI).GetMethod(
                "StartPlayingGame", BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (start != null && seen.Add(start)) yield return start;
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract.EnumerateStartupMethods())
                if (seen.Add(method)) yield return method;
            foreach (string name in new[] { "SpawnPlayer", "ResetPlayerPosition",
                         "InitLocalPlayer" })
            {
                MethodInfo method = NativeStartupRuntimeSchedulerContract
                    .FindPlayerMethod(name);
                if (method != null && seen.Add(method)) yield return method;
            }
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract
                         .EnumerateLoadingGuiHideTweenCallbacks())
                if (seen.Add(method)) yield return method;
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract
                         .EnumerateLoadingGuiHideTimerCallbacks())
                if (seen.Add(method)) yield return method;
            foreach (MethodBase method in new MethodBase[]
                     {
                         typeof(LoadingGUI).GetMethod("Hide",
                             BindingFlags.Static | BindingFlags.Public |
                             BindingFlags.NonPublic),
                         typeof(LoadingGUI).GetMethod("ShowBlackBackground",
                             BindingFlags.Static | BindingFlags.Public |
                             BindingFlags.NonPublic, null,
                             new[] { typeof(bool), typeof(bool) }, null),
                         typeof(GameSave).GetMethod("LateSaveFixer",
                             BindingFlags.Instance | BindingFlags.Public |
                             BindingFlags.NonPublic, null, Type.EmptyTypes, null)
                     })
                if (method != null && seen.Add(method)) yield return method;
            if (PrewarmUpdateMethod != null && seen.Add(PrewarmUpdateMethod))
                yield return PrewarmUpdateMethod;
        }

        internal static bool SupportsCurrentNativeMethods(out string reason)
        {
            reason = "";
            var required = new HashSet<MethodBase>();
            MethodInfo start = typeof(SaveSlotsMenuGUI).GetMethod(
                "StartPlayingGame", BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (start == null)
            {
                reason = "The native StartPlayingGame method is unavailable.";
                return false;
            }
            required.Add(start);
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract.EnumerateStartupMethods())
                required.Add(method);
            foreach (string name in new[] { "SpawnPlayer", "ResetPlayerPosition",
                         "InitLocalPlayer" })
            {
                MethodInfo method = NativeStartupRuntimeSchedulerContract
                    .FindPlayerMethod(name);
                if (method == null)
                {
                    reason = "The native PlayerComponent." + name + " method is unavailable.";
                    return false;
                }
                required.Add(method);
            }
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract
                         .EnumerateLoadingGuiHideTweenCallbacks())
                required.Add(method);
            foreach (MethodInfo method in
                     NativeStartupRuntimeSchedulerContract
                         .EnumerateLoadingGuiHideTimerCallbacks())
                required.Add(method);
            foreach (MethodBase method in new MethodBase[]
                     {
                         typeof(LoadingGUI).GetMethod("Hide",
                             BindingFlags.Static | BindingFlags.Public |
                             BindingFlags.NonPublic),
                         typeof(LoadingGUI).GetMethod("ShowBlackBackground",
                             BindingFlags.Static | BindingFlags.Public |
                             BindingFlags.NonPublic, null,
                             new[] { typeof(bool), typeof(bool) }, null),
                         typeof(GameSave).GetMethod("LateSaveFixer",
                             BindingFlags.Instance | BindingFlags.Public |
                             BindingFlags.NonPublic, null, Type.EmptyTypes, null)
                     })
                if (method != null) required.Add(method);
            if (PrewarmUpdateMethod == null)
            {
                reason = "The native GameAwakenerEngine.Update method is unavailable.";
                return false;
            }
            required.Add(PrewarmUpdateMethod);
            foreach (MethodBase method in required)
            {
                if (!Validation.TryGetValue(method, out bool supported) || !supported)
                {
                    reason = "The original native startup IL has no verified safe continuation fence at " +
                        method.DeclaringType?.FullName + "." + method.Name + ".";
                    return false;
                }
            }
            return true;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, ILGenerator generator,
            MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            bool isPrewarmUpdate = __originalMethod == PrewarmUpdateMethod;
            MethodInfo continueMethod = isPrewarmUpdate
                ? ContinuePrewarmMethod : ContinueMethod;
            Func<MethodInfo, bool> isFenceCall = isPrewarmUpdate
                ? IsNativePrewarmRestore
                : called =>
                    NativeStartupRuntimeSchedulerContract.IsNativeStartupBoundaryMethod(called) ||
                    (called.DeclaringType == typeof(UnityEngine.Object) &&
                     called.Name == "Instantiate") ||
                    called.ReturnType == typeof(void);
            Func<MethodInfo, bool> mayPreserveResult = called =>
                (called.DeclaringType == typeof(GJTimer) &&
                 called.Name == "AddTimer" && called.ReturnType == typeof(GJTimer)) ||
                NativeStartupRuntimeSchedulerContract.IsNativeConditionalChecker(called) ||
                IsNativePrewarmRestore(called) ||
                (called.DeclaringType == typeof(PlayerComponent) &&
                 called.Name == "SpawnPlayer" &&
                 called.ReturnType == typeof(PlayerComponent)) ||
                (called.DeclaringType == typeof(UnityEngine.Object) &&
                 called.Name == "Instantiate" &&
                 called.ReturnType == typeof(GameObject));
            IList<CodeInstruction> rewritten = code;
            bool supported = continueMethod != null && __originalMethod != null &&
                NativeStartupControlFlowFence.TryInject(code, generator,
                    __originalMethod, continueMethod, isFenceCall,
                    mayPreserveResult, requireFence: isPrewarmUpdate,
                    out rewritten);
            if (supported)
            {
                supported = NativeStartupRuntimeSchedulerContract
                    .TryRewriteSchedulerCallsites(rewritten, __originalMethod,
                        out IList<CodeInstruction> schedulerRewritten);
                if (supported) rewritten = schedulerRewritten;
            }
            if (__originalMethod != null) Validation[__originalMethod] = supported;
            return supported ? rewritten : code;
        }


    }
}
