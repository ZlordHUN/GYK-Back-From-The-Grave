using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Notes FI, FL, FQ (decision 111): a zombie worker's link and take are decided by the host. The four native expression
    /// bodies are compiler-generated lambdas of SmartExpression.CheckExpressionInit. They have no name to patch, so they are
    /// found by their IL: the two bodies that call WorldMap.SpawnZombieWorkerFromStock are the links, and the two that call
    /// WorldMap.RemoveZombieWorkerToStock are the takes. The rule accepts exactly that set (ZombieWorkerLinkTakeSelection).
    /// If the set is other than that, Prepare refuses, nothing is patched, and one line is logged.
    /// </summary>
    [HarmonyPatch]
    internal static class ZombieWorkerLinkTakePatches
    {
        private static readonly Dictionary<IntPtr, ZombieWorkerHeldKind> Held = new Dictionary<IntPtr, ZombieWorkerHeldKind>();
        private static readonly List<MethodBase> Targets = new List<MethodBase>();
        private static bool refusalLogged;
        private static readonly MethodInfo NativeRemove = AccessTools.Method(typeof(WorldMap), "RemoveZombieWorkerToStock",
            new[] { typeof(WorldGameObject), typeof(string) });
        private static readonly MethodInfo ShimRemove = AccessTools.Method(typeof(ZombieWorkerRemovalShims),
            nameof(ZombieWorkerRemovalShims.RemoveWorkerToStock));
        private static readonly FieldInfo BenchField = typeof(SmartExpression).GetField(
            "_wgo", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// What one host-run body keeps from its prefix to its postfix and finalizer: the lease of a native take, or the capture
        /// of a native link. At most one is set.
        /// </summary>
        internal sealed class LinkTakeState
        {
            internal ZombieWorkerRemovalHold.NativeStockMutationCall Take;
            internal ZombieWorkerHostMoves.LinkCapture Link;
        }

        /// <summary>Harmony calls Prepare before it resolves TargetMethods. False patches nothing.</summary>
        private static bool Prepare()
        {
            Held.Clear();
            Targets.Clear();
            var found = new List<KeyValuePair<MethodInfo, ZombieWorkerHeldKind>>();
            var selected = new List<KeyValuePair<MethodInfo, ZombieWorkerHeldKind>>();
            try
            {
                var methods = new List<MethodInfo>();
                CollectDeclaredMethods(typeof(SmartExpression), methods);
                foreach (MethodInfo method in methods)
                {
                    if (!CallsWorldMapZombieStock(method, out bool spawns, out bool removes))
                        return Refuse("the IL of a SmartExpression body could not be read");
                    ZombieWorkerHeldKind kind = ZombieWorkerLinkTakeSelection.Classify(spawns, removes);
                    if (kind != ZombieWorkerHeldKind.Ignored)
                        found.Add(new KeyValuePair<MethodInfo, ZombieWorkerHeldKind>(method, kind));
                }

                if (!ZombieWorkerLinkTakeSelection.TrySelect(found, selected))
                    return Refuse("the IL scan found " + found.Count + " zombie stock bodies, not two links and two takes");
            }
            catch (Exception)
            {
                return Refuse("the IL scan failed");
            }

            foreach (KeyValuePair<MethodInfo, ZombieWorkerHeldKind> entry in selected)
            {
                Held[entry.Key.MethodHandle.Value] = entry.Value;
                Targets.Add(entry.Key);
            }

            return true;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            return Targets.ToArray();
        }

        /// <summary>
        /// On a guest's game the native link or take is held: it sends the request and returns its no-op value. Every
        /// other call runs as it does.
        /// </summary>
        [HarmonyPrefix]
        private static bool LinkTakeHold_Prefix(object __instance, MethodBase __originalMethod, ref object __result,
            out LinkTakeState __state)
        {
            __state = null;
            if (__originalMethod == null || !Held.TryGetValue(__originalMethod.MethodHandle.Value, out ZombieWorkerHeldKind kind))
                return true;
            if (!ZombieWorkerLinkTakeHold.TryHold(__instance as SmartExpression, kind, out bool result))
            {
                if (kind == ZombieWorkerHeldKind.Link)
                {
                    // The host's own link: capture the bench and the worker in the overhead slot before the native body clears it,
                    // so the postfix can announce the link once.
                    ZombieWorkerHostMoves.LinkCapture capture = CaptureHostLink(__instance as SmartExpression);
                    if (capture != null)
                        __state = new LinkTakeState { Link = capture };
                    return true;
                }

                ZombieWorkerRemovalHold.NativeStockMutationCall take = null;
                if (kind != ZombieWorkerHeldKind.Take ||
                    ZombieWorkerLinkTakeHold.TryBeginNativeTake(__instance as SmartExpression, out take))
                {
                    if (take != null)
                        __state = new LinkTakeState { Take = take };
                    return true;
                }

                __result = false;
                return false;
            }
            __result = result;
            return false;
        }

        [HarmonyPostfix]
        private static void LinkTakeHold_Postfix(LinkTakeState __state, object __result)
        {
            __state?.Take?.CompleteFromNativeEntry(false);
            if (__state?.Link != null)
                ZombieWorkerHostMoves.AfterLink(__state.Link, __result is bool linked && linked);
        }

        [HarmonyFinalizer]
        private static Exception LinkTakeHold_Finalizer(Exception __exception, LinkTakeState __state)
        {
            if (__exception != null)
                __state?.Take?.CompleteFromNativeEntry(true);
            return __exception;
        }

        /// <summary>
        /// The bench (SmartExpression._wgo) and the worker in the host player's overhead slot, for a host link. Null when this game
        /// does not host an online session, or when the overhead slot holds no working zombie. Reads only.
        /// </summary>
        private static ZombieWorkerHostMoves.LinkCapture CaptureHostLink(SmartExpression expression)
        {
            try
            {
                WorldGameObject bench = expression == null || BenchField == null
                    ? null
                    : BenchField.GetValue(expression) as WorldGameObject;
                Item overhead = MainGame.me?.player?.components?.character?.GetOverheadItem();
                if (bench == null || !ZombieWorkerLinkTakeHold.IsWorkingZombieItem(overhead) || overhead.worker == null)
                    return null;
                return ZombieWorkerHostMoves.BeginLink(bench, overhead.worker.worker_unique_id);
            }
            catch (Exception)
            {
                return null;
            }
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> LinkTake_Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            if (NativeRemove == null || ShimRemove == null)
                throw new InvalidOperationException("[ZombieWorker] The expression stock-call targets did not resolve.");
            if (__originalMethod == null || !Held.TryGetValue(__originalMethod.MethodHandle.Value, out ZombieWorkerHeldKind kind))
                throw new InvalidOperationException("[ZombieWorker] A selected expression body has no link/take kind.");

            var body = new List<CodeInstruction>(instructions);
            int replaced = 0;
            foreach (CodeInstruction instruction in body)
            {
                if (!instruction.Calls(NativeRemove)) continue;
                if (kind != ZombieWorkerHeldKind.Take)
                    throw new InvalidOperationException("[ZombieWorker] A link expression unexpectedly removes a worker.");
                instruction.opcode = OpCodes.Call;
                instruction.operand = ShimRemove;
                replaced++;
            }
            if (kind == ZombieWorkerHeldKind.Take && replaced != 1 || kind == ZombieWorkerHeldKind.Link && replaced != 0)
                throw new InvalidOperationException("[ZombieWorker] The selected " + kind + " expression has " + replaced +
                    " native stock calls; its expected call count did not match.");
            return body;
        }

        private static void CollectDeclaredMethods(Type type, List<MethodInfo> into)
        {
            into.AddRange(AccessTools.GetDeclaredMethods(type));
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                CollectDeclaredMethods(nested, into);
        }

        /// <summary>
        /// True when the scan read the method, with whether its body calls WorldMap.SpawnZombieWorkerFromStock and whether
        /// it calls WorldMap.RemoveZombieWorkerToStock. False when the body could not be read: the scan then refuses.
        /// Abstract and generic methods have no body to read here and call nothing.
        /// </summary>
        private static bool CallsWorldMapZombieStock(MethodInfo method, out bool spawns, out bool removes)
        {
            spawns = false;
            removes = false;
            if (method.IsAbstract || method.ContainsGenericParameters)
                return true;

            MethodBody body = method.GetMethodBody();
            List<int> tokens = body == null ? null : ZombieWorkerIlCalls.CallTokens(body.GetILAsByteArray());
            if (tokens == null)
                return false;

            foreach (int token in tokens)
            {
                MethodBase callee;
                try
                {
                    callee = method.Module.ResolveMethod(token);
                }
                catch (Exception)
                {
                    return false;
                }

                if (callee == null || callee.DeclaringType != typeof(WorldMap))
                    continue;
                if (callee.Name == "SpawnZombieWorkerFromStock")
                    spawns = true;
                else if (callee.Name == "RemoveZombieWorkerToStock")
                    removes = true;
            }

            return true;
        }

        private static bool Refuse(string reason)
        {
            if (!refusalLogged)
            {
                refusalLogged = true;
                CoopMod.Logger.LogWarning("[ZombieWorker] Link and take hold not installed: " + reason + ".");
            }

            return false;
        }
    }
}
