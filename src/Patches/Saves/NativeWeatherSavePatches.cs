using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>Admit the full-save weather graph before native publication and
    /// stop obsolete capture/install continuations at actual serializer sinks.
    /// Previously executed native callbacks are not rolled back.</summary>
    [HarmonyPatch]
    public static class NativeWeatherSavePatches
    {
        private static readonly FieldInfo EngineInstance = typeof(EnvironmentEngine).GetField("_me",
            BindingFlags.Static | BindingFlags.NonPublic);
        [ThreadStatic] private static WeatherScope active;
        [ThreadStatic] private static bool preparing;
        private static InvalidDataException Refused(string reason) =>
            new InvalidDataException("Online saved weather refused: " + reason);

        private static WeatherScope PrepareScope(EnvironmentEngine engine, EnvironmentEngine.EnvironmentEngineData data, bool installing)
        {
            preparing = true;
            try { return new WeatherScope(engine, data, installing); }
            finally { preparing = false; }
        }

        public sealed class WeatherScope
        {
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save = MainGame.me?.save;
            private readonly CampaignMapManifestPatches.MapOperationScope lifetime;
            private readonly EnvironmentEngine engine;
            private readonly EnvironmentEngine.EnvironmentEngineData original, candidate;
            private readonly NativeWeatherSaveBoundary.Graph graph;
            private readonly SmartWeatherState[] states, targets;
            private readonly SmartController[] controllers;
            private readonly GraveyardKeeperCoop.Multiplayer.WeatherControllerBindings bindings;
            private readonly string[] names;
            private readonly SmartWeatherState.WeatherType[] types;
            internal readonly bool Installing;
            internal bool InState;

            internal WeatherScope(EnvironmentEngine engine, EnvironmentEngine.EnvironmentEngineData data, bool installing)
            {
                this.engine = engine; candidate = data; original = engine?.data; Installing = installing;
                if (data == null || !GraveyardKeeperCoop.Multiplayer.WeatherSnapshotState.NativeWeatherComponentsCurrent(engine))
                    throw Refused("native weather data or covered targets are absent");
                lifetime = new CampaignMapManifestPatches.MapOperationScope(save?.map, requireCurrentMap: true);
                if (!NativeWeatherSaveBoundary.TryCapture(data, out graph, out string error)) throw Refused(error);
                states = engine?.states;
                bindings = new GraveyardKeeperCoop.Multiplayer.WeatherControllerBindings(engine);
                if (states == null || states.Length > NativeWeatherSaveBoundary.MaxEntries) throw Refused("native controller targets unavailable");
                targets = (SmartWeatherState[])states.Clone();
                controllers = new SmartController[targets.Length]; names = new string[targets.Length];
                types = new SmartWeatherState.WeatherType[targets.Length];
                for (int i = 0; i < targets.Length; i++)
                {
                    SmartWeatherState target = targets[i];
                    if (target == null || target.GetType() != typeof(SmartWeatherState) || target.controller == null ||
                        target.controller.GetType() != typeof(SmartController)) throw Refused("native weather target/controller changed type or disappeared");
                    controllers[i] = target.controller; types[i] = target.type; names[i] = target.name;
                }
                Require(false);
                if (installing)
                {
                    // Native capture produces one row per target. Do not let a
                    // valid-looking repeated-row frame amplify full graph checks
                    // and native writes beyond the current target set.
                    if (data.serialized_states.Count > targets.Length) throw Refused("saved weather exceeds native target count");
                    foreach (var row in data.serialized_states) Resolve(row);
                }
                Require(false);
            }

            internal void Require(bool published)
            {
                if (!GraveyardKeeperCoop.Multiplayer.WeatherSnapshotState.NativeWeatherComponentsCurrent(engine) || !ReferenceEquals(EngineInstance?.GetValue(null), engine) ||
                    !lifetime.IsCurrent() || !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game?.save, save) ||
                    !ReferenceEquals(engine.data, published ? candidate : original) ||
                    !ReferenceEquals(engine.states, states) || !graph.IsCurrent(candidate) ||
                    !bindings.IsCurrent(engine) ||
                    (Installing && !NativeWeatherSaveBoundary.IsSavedData(save, candidate)))
                    throw Refused("save, session, engine or candidate was replaced");
                for (int i = 0; i < targets.Length; i++)
                    if (!ReferenceEquals(states[i], targets[i]) || targets[i] == null ||
                        !ReferenceEquals(targets[i].controller, controllers[i]) || targets[i].type != types[i] ||
                        targets[i].name != names[i]) throw Refused("native weather target binding changed");
                // Native name reads may enter patched Unity code; terminal roots
                // and the passive source graph must still match afterward.
                if (!lifetime.IsCurrent() || !GraveyardKeeperCoop.Multiplayer.WeatherSnapshotState.NativeWeatherComponentsCurrent(engine) ||
                    !ReferenceEquals(EngineInstance?.GetValue(null), engine) || !ReferenceEquals(engine.states, states) ||
                    !bindings.IsCurrent(engine) ||
                    !ReferenceEquals(engine.data, published ? candidate : original) || !graph.IsCurrent(candidate) ||
                    (Installing && !NativeWeatherSaveBoundary.IsSavedData(save, candidate)))
                    throw Refused("weather continuation changed during target validation");
                for (int i = 0; i < targets.Length; i++)
                    if (!ReferenceEquals(states[i], targets[i]) ||
                        !ReferenceEquals(targets[i].controller, controllers[i]) || targets[i].type != types[i])
                        throw Refused("weather target changed during name validation");
            }

            private SmartWeatherState Resolve(SmartWeatherState.SerializedWeatherState row)
            {
                for (int i = 0; i < targets.Length; i++)
                    if (names[i] == row.name)
                    {
                        if (types[i] != row.type) throw Refused("saved weather name/type does not match its native target");
                        return targets[i]; // Retain native first-name-match semantics.
                    }
                throw Refused("saved weather state has no native target");
            }

            internal void BeforeState(SmartWeatherState target, SmartWeatherState.SerializedWeatherState row)
            {
                if (!Installing || InState) throw Refused("reentrant weather state mutation");
                Require(true);
                if (!NativeWeatherSaveBoundary.IsSerializedStateValid(row) || !ReferenceEquals(Resolve(row), target))
                    throw Refused("weather state is not bound to this target");
                bool found = false;
                foreach (var saved in candidate.serialized_states)
                    if (NativeWeatherSaveBoundary.SameSerializedState(saved, row)) { found = true; break; }
                if (!found) throw Refused("weather state does not match the admitted saved document");
                InState = true;
            }

            internal void RequireCapturedState(SmartWeatherState target, SmartWeatherState.SerializedWeatherState row)
            {
                if (!NativeWeatherSaveBoundary.IsSerializedStateValid(row)) throw Refused("native weather serializer returned an invalid record");
                int index = Array.IndexOf(targets, target);
                if (index < 0 || row.name != names[index] || row.type != types[index])
                    throw Refused("native weather serializer returned a foreign target record");
            }
        }

        [HarmonyPatch(typeof(EnvironmentEngine), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Capture_Prefix(EnvironmentEngine __instance)
        {
            if (active != null || preparing) throw Refused("reentrant native weather capture/install");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            var scope = PrepareScope(__instance, __instance?.data, false);
            active = scope;
            try
            {
                var staged = new List<SmartWeatherState.SerializedWeatherState>(__instance.states.Length);
                // Preserve the native empty-target cache initialization, but do
                // not clear its previous serialized list before all rows pass.
                if (__instance.states.Length == 0) { __instance.Awake(); scope.Require(false); }
                foreach (var state in __instance.states)
                {
                    scope.Require(false);
                    var row = state.Serialize();
                    scope.Require(false);
                    scope.RequireCapturedState(state, row);
                    staged.Add(row);
                }
                scope.Require(false);
                __instance.data.serialized_states = staged;
                return false;
            }
            finally { if (ReferenceEquals(active, scope)) active = null; }
        }

        [HarmonyPatch(typeof(EnvironmentEngine), "DeserializeData")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void Install_Prefix(EnvironmentEngine __instance, EnvironmentEngine.EnvironmentEngineData loaded_data, out WeatherScope __state)
        {
            __state = null;
            if (active != null || preparing) throw Refused("reentrant native weather capture/install");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary() || loaded_data == null) return;
            __state = PrepareScope(__instance, loaded_data, true);
            active = __state;
        }

        [HarmonyPatch(typeof(EnvironmentEngine), "DeserializeData")]
        [HarmonyPostfix]
        public static void Install_Postfix(WeatherScope __state) => __state?.Require(true);

        [HarmonyPatch(typeof(EnvironmentEngine), "DeserializeData")]
        [HarmonyFinalizer]
        public static Exception Install_Finalizer(Exception __exception, WeatherScope __state)
        {
            try { if (__exception == null) __state?.Require(true); }
            catch (Exception changed) { return changed; }
            finally { if (ReferenceEquals(active, __state)) active = null; }
            return __exception;
        }

        [HarmonyPatch(typeof(SmartWeatherState), "Deserialize")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void State_Prefix(SmartWeatherState __instance, SmartWeatherState.SerializedWeatherState state, out WeatherScope __state)
        {
            __state = null;
            if (preparing) throw Refused("weather mutation during scope preparation");
            WeatherScope scope = active;
            scope?.BeforeState(__instance, state);
            // A refused reentrant child must not clear its caller's active flag.
            __state = scope;
        }

        [HarmonyPatch(typeof(SmartWeatherState), "Deserialize")]
        [HarmonyPostfix]
        public static void State_Postfix(WeatherScope __state) => __state?.Require(true);

        [HarmonyPatch(typeof(SmartWeatherState), "Deserialize")]
        [HarmonyFinalizer]
        public static Exception State_Finalizer(Exception __exception, WeatherScope __state)
        {
            // Finalizers run after all postfixes. A later postfix may replace
            // the source list even after our own postfix admitted it; detect
            // that before native enumeration advances or any later row writes.
            try { if (__exception == null) __state?.Require(true); }
            catch (Exception changed) { return changed; }
            finally { if (__state != null) __state.InState = false; }
            return __exception;
        }
    }
}
