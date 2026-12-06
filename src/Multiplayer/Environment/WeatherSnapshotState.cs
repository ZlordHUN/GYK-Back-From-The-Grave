using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Read-only full capture and all-assets-first preparation. Publication still
    /// invokes native presentation callbacks: this adapter does not issue applied
    /// receipts or claim rollback/atomicity after those callbacks begin.
    /// </summary>
    internal sealed class WeatherSnapshotState
    {
        private const BindingFlags PrivateFields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo Preset = typeof(GameSave).GetField("_environment_preset", PrivateFields);
        private static readonly FieldInfo StoredPreset = typeof(GameSave).GetField("_stored_environment_preset", PrivateFields);
        private static readonly FieldInfo LutName = typeof(WeatherStateBase).GetField("_lut_texture_name", PrivateFields);
        private static readonly FieldInfo LutCacheName = typeof(WeatherStateBase).GetField("_cached_lut_texture_name", PrivateFields);
        private static readonly FieldInfo LutCache = typeof(WeatherStateBase).GetField("_lut_texture", PrivateFields);
        private static readonly FieldInfo CurrentAmount = typeof(SmartWeatherState).GetField("_cur_amount", PrivateFields);
        private static readonly FieldInfo Enabled = typeof(SmartWeatherState).GetField("_enabled", PrivateFields);
        private static readonly FieldInfo PreviouslyEnabled = typeof(SmartWeatherState).GetField("_previously_enabled", PrivateFields);

        private readonly MainGame game;
        private readonly GameSave save;
        private readonly WorldGameObject player;
        private readonly Item playerData;
        private readonly object map, logics, root;
        private readonly EnvironmentEngine env;
        private readonly EnvironmentEngine.EnvironmentEngineData data;
        private readonly TimeOfDay clock;
        private readonly float localTimeOfDay;
        private readonly SteamP2PManager transport;
        private readonly SteamLobbyManager lobby;
        private readonly OnlineCoopManager online;
        private readonly SmartWeatherState[] states, stateObjects;
        private readonly SmartController[] controllers;
        private readonly WeatherControllerBindings controllerBindings;
        private readonly List<SwitchableWeatherState> nature, local;
        private readonly List<ForcedWeatherState> forced;
        private readonly List<LUTAtom> luts;
        private readonly SwitchableWeatherState[] natureItems, localItems;
        private readonly ForcedWeatherState[] forcedItems;
        private readonly LUTAtom[] lutItems;
        private readonly Texture2D[] lineTextures, atomTextures;
        private readonly string[] lineCacheNames;
        private readonly List<SmartWeatherState.SerializedWeatherState> savedStates;
        private readonly SmartWeatherState.SerializedWeatherState[] savedStateItems;
        private readonly object lutController;
        private readonly byte[] capturedBytes;
        public WeatherSnapshot Snapshot { get; }

        private WeatherSnapshotState()
        {
            if (!NativeWeatherRecordSchemaCovered() || !NativeWeatherComponentSchemaCovered())
                throw new InvalidOperationException("Native weather record schema is not covered.");
            game = MainGame.me;
            save = game?.save;
            player = game?.player;
            playerData = player?.data;
            map = save?.map;
            logics = save?.game_logics;
            root = game?.world_root;
            env = EnvironmentEngine.me;
            clock = TimeOfDay.me;
            localTimeOfDay = clock == null ? 0f : clock.time_of_day;
            data = env?.data;
            transport = SteamP2PManager.Instance;
            lobby = SteamLobbyManager.Instance;
            online = OnlineCoopManager.Instance;
            if (!NativeWeatherComponentsCurrent(env) || game == null || save == null || player == null || playerData == null || map == null ||
                logics == null || root == null || env == null || clock == null || data == null ||
                env.states == null || data.nature_weather_line == null || data.local_weather_line == null ||
                data.forced_weather_line == null || data.lut_line == null || data.serialized_states == null ||
                data.lut_controller == null || Preset == null || StoredPreset == null || LutName == null ||
                LutCacheName == null || LutCache == null || CurrentAmount == null || Enabled == null || PreviouslyEnabled == null)
                throw new InvalidOperationException("Native weather state is not initialized completely.");
            states = env.states;
            controllerBindings = new WeatherControllerBindings(env);
            stateObjects = (SmartWeatherState[])states.Clone();
            controllers = new SmartController[states.Length];
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == null || states[i].controller == null) throw new InvalidOperationException("Missing weather controller.");
                controllers[i] = states[i].controller;
            }
            nature = data.nature_weather_line; natureItems = nature.ToArray();
            local = data.local_weather_line; localItems = local.ToArray();
            forced = data.forced_weather_line; forcedItems = forced.ToArray();
            luts = data.lut_line; lutItems = luts.ToArray();
            savedStates = data.serialized_states; savedStateItems = savedStates.ToArray();
            lutController = data.lut_controller;
            var lines = AllLineItems();
            lineTextures = new Texture2D[lines.Count];
            lineCacheNames = new string[lines.Count];
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i] == null) throw new InvalidOperationException("Null weather timeline item.");
                lineTextures[i] = LutCache.GetValue(lines[i]) as Texture2D;
                lineCacheNames[i] = LutCacheName.GetValue(lines[i]) as string;
            }
            atomTextures = new Texture2D[lutItems.Length];
            for (int i = 0; i < lutItems.Length; i++)
            {
                if (lutItems[i] == null) throw new InvalidOperationException("Null weather LUT atom.");
                atomTextures[i] = lutItems[i].lut_texture;
            }
            Snapshot = CaptureBody();
            if (!WeatherSnapshotCodec.TryEncode(1, 1, 1, 1, Snapshot, out capturedBytes))
                throw new InvalidOperationException("Native weather exceeds the complete snapshot grammar.");
        }

        public static bool TryCapture(out WeatherSnapshotState capture)
        {
            capture = null;
            if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !NativeWeatherRecordSchemaCovered() ||
                !MainGame.game_started) return false;
            EnvironmentEngine nativeEnvironment = EnvironmentEngine.me;
            if (!NativeWeatherComponentsCurrent(nativeEnvironment) ||
                !NativeWeatherRecordInstancesCurrent(nativeEnvironment.data)) return false;
            var candidate = new WeatherSnapshotState();
            if (!candidate.IsStillCurrent()) return false;
            capture = candidate;
            return true;
        }

        // A deferred presentation may outlive an indoor/outdoor transition, but
        // never the native world or any receiver/controller instance it captured.
        public bool IsNativeLifetimeCurrent()
        {
            var currentEnv = EnvironmentEngine.me;
            var currentClock = TimeOfDay.me;
            if (!NativeWeatherRecordSchemaCovered() || !NativeWeatherComponentsCurrent(currentEnv) || !MainGame.game_started || game == null || player == null || env == null || clock == null ||
                currentEnv == null || currentClock == null || !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save, save) || !ReferenceEquals(game.player, player) ||
                !ReferenceEquals(player.data, playerData) || !ReferenceEquals(save.map, map) ||
                !ReferenceEquals(save.game_logics, logics) || !ReferenceEquals(game.world_root, root) || game.world_root == null ||
                !ReferenceEquals(currentEnv, env) || !ReferenceEquals(currentClock, clock) ||
                !ReferenceEquals(env.data, data) || !ReferenceEquals(env.states, states) ||
                !controllerBindings.IsCurrent(env) ||
                data.lut_controller == null || !ReferenceEquals(data.lut_controller, lutController) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online)) return false;
            for (int i = 0; i < stateObjects.Length; i++)
                if (stateObjects[i] == null || controllers[i] == null || !ReferenceEquals(states[i], stateObjects[i]) ||
                    !ReferenceEquals(states[i].controller, controllers[i])) return false;
            return true;
        }

        public bool IsContextCurrent()
        {
            return WeatherSnapshotCodec.EnsureWireFieldCoverage() && NativeWeatherRecordSchemaCovered() &&
                IsNativeLifetimeCurrent() && (int)data.state == Snapshot.EngineState &&
                save.day == Snapshot.Day && clock.time_of_day.Equals(localTimeOfDay) &&
                env.auto_adjust_time == Snapshot.AutoAdjustTime &&
                string.Equals(Preset.GetValue(save) as string ?? string.Empty, Snapshot.EnvironmentPresetName, StringComparison.Ordinal) &&
                string.Equals(StoredPreset.GetValue(save) as string ?? string.Empty, Snapshot.StoredEnvironmentPresetName, StringComparison.Ordinal);
        }

        public bool MatchesPresentationContext(WeatherSnapshot snapshot)
        {
            return snapshot != null && Snapshot.EngineState == snapshot.EngineState &&
                string.Equals(Snapshot.EnvironmentPresetName, snapshot.EnvironmentPresetName, StringComparison.Ordinal);
        }

        public bool IsStillCurrent()
        {
            if (!NativeWeatherRecordInstancesCurrent(data) || !IsContextCurrent() || !SameList(data.nature_weather_line, nature, natureItems) ||
                !SameList(data.local_weather_line, local, localItems) || !SameList(data.forced_weather_line, forced, forcedItems) ||
                !SameList(data.lut_line, luts, lutItems) || !ReferenceEquals(data.serialized_states, savedStates) ||
                savedStates.Count != savedStateItems.Length) return false;
            for (int i = 0; i < savedStateItems.Length; i++)
                if (!savedStates[i].Equals(savedStateItems[i])) return false;
            var lines = AllLineItems();
            for (int i = 0; i < lines.Count; i++)
                if (!ReferenceEquals(LutCache.GetValue(lines[i]), lineTextures[i]) ||
                    !string.Equals(LutCacheName.GetValue(lines[i]) as string, lineCacheNames[i], StringComparison.Ordinal)) return false;
            for (int i = 0; i < lutItems.Length; i++)
                if (!ReferenceEquals(lutItems[i].lut_texture, atomTextures[i])) return false;
            if (!WeatherSnapshotCodec.TryEncode(1, 1, 1, 1, CaptureBody(), out var current) || current.Length != capturedBytes.Length) return false;
            for (int i = 0; i < current.Length; i++) if (current[i] != capturedBytes[i]) return false;
            return IsContextCurrent();
        }

        private static bool SameList<T>(List<T> current, List<T> expected, T[] items) where T : class
        {
            if (!ReferenceEquals(current, expected) || current.Count != items.Length) return false;
            for (int i = 0; i < items.Length; i++)
                if (current[i] == null || current[i].GetType() != typeof(T) || !ReferenceEquals(current[i], items[i])) return false;
            return true;
        }

        internal static bool NativeWeatherRecordSchemaCovered() => WeatherNativeRecordVocabulary.EnsureCoverage(
            typeof(EnvironmentEngine.EnvironmentEngineData), typeof(WeatherStateBase),
            typeof(SwitchableWeatherState), typeof(ForcedWeatherState), typeof(LUTAtom),
            typeof(SmartWeatherState.SerializedWeatherState));

        internal static bool NativeWeatherComponentSchemaCovered() => WeatherNativeComponentSchema.EnsureCoverage(
            typeof(EnvironmentEngine), typeof(SmartWeatherState), typeof(SmartController), typeof(SmartControllerParameter));

        internal static bool NativeWeatherComponentsCurrent(EnvironmentEngine engine)
        {
            if (!NativeWeatherComponentSchemaCovered() || engine == null || engine.GetType() != typeof(EnvironmentEngine) ||
                engine.states == null || engine.states.GetType() != typeof(SmartWeatherState[]) || engine.states.Length > 16384) return false;
            foreach (SmartWeatherState state in engine.states)
            {
                if (state == null || state.GetType() != typeof(SmartWeatherState) || state.controller == null ||
                    state.controller.GetType() != typeof(SmartController)) return false;
                var parameters = state.controller.parameters;
                if (parameters == null || parameters.GetType() != typeof(List<SmartControllerParameter>) || parameters.Count > 16384) return false;
                foreach (SmartControllerParameter parameter in parameters)
                    if (parameter == null || parameter.GetType() != typeof(SmartControllerParameter)) return false;
            }
            return true;
        }

        internal static bool NativeWeatherRecordInstancesCurrent(EnvironmentEngine.EnvironmentEngineData nativeData)
        {
            return nativeData != null && nativeData.GetType() == typeof(EnvironmentEngine.EnvironmentEngineData) &&
                ExactRecordList(nativeData.nature_weather_line) && ExactRecordList(nativeData.local_weather_line) &&
                ExactRecordList(nativeData.forced_weather_line) && ExactRecordList(nativeData.lut_line) &&
                nativeData.serialized_states != null;
        }

        private static bool ExactRecordList<T>(List<T> items) where T : class
        {
            if (items == null) return false;
            for (int i = 0; i < items.Count; i++)
                if (ReferenceEquals(items[i], null) || items[i].GetType() != typeof(T)) return false;
            return true;
        }

        private List<WeatherStateBase> AllLineItems()
        {
            var result = new List<WeatherStateBase>(natureItems.Length + localItems.Length + forcedItems.Length);
            result.AddRange(natureItems); result.AddRange(localItems); result.AddRange(forcedItems);
            return result;
        }

        private WeatherSnapshot CaptureBody()
        {
            var scalars = new List<WeatherScalar>();
            var serialized = new List<SerializedWeatherStateWire>();
            foreach (SmartWeatherState state in states)
            {
                if (state == null || state.controller == null) throw new InvalidOperationException("Missing native weather state.");
                float amount = (float)CurrentAmount.GetValue(state);
                scalars.Add(new WeatherScalar((int)state.type, state.value, state.forced_value, state.nature_value,
                    state.controller.value, amount, state.speed, state.max));
                serialized.Add(new SerializedWeatherStateWire(state.name, (int)state.type, state.controller.value,
                    state.value, state.forced_value, state.nature_value, amount, state.speed, state.max,
                    (bool)Enabled.GetValue(state), (bool)PreviouslyEnabled.GetValue(state)));
            }
            var atoms = new List<LutAtomWire>();
            foreach (LUTAtom atom in data.lut_line)
            {
                if (atom == null) throw new InvalidOperationException("Null native LUT atom.");
                string name = atom.lut_name;
                if (string.IsNullOrEmpty(name) && atom.lut_texture != null) name = atom.lut_texture.name;
                atoms.Add(new LutAtomWire(name ?? string.Empty, atom.value));
            }
            var forcedLine = new List<ForcedWeatherWire>();
            foreach (ForcedWeatherState item in data.forced_weather_line)
                forcedLine.Add(new ForcedWeatherWire(CaptureBase(item), item.t_flat, item.t_dec));
            return new WeatherSnapshot(save.day, clock.GetTimeK(), env.weather_is_forced, scalars,
                CaptureSwitchable(data.nature_weather_line), forcedLine, (int)data.state, (int)data.prev_state,
                data.stored_state.HasValue ? (int?)data.stored_state.Value : null, env.auto_adjust_time,
                Preset.GetValue(save) as string ?? string.Empty, StoredPreset.GetValue(save) as string ?? string.Empty,
                CaptureSwitchable(data.local_weather_line), atoms, serialized);
        }

        private static WeatherBaseWire CaptureBase(WeatherStateBase state)
        {
            if (state == null) throw new InvalidOperationException("Null native weather item.");
            // The public LUT getter lazily loads assets and changes native caches.
            return new WeatherBaseWire(state.t_start, state.t_atk, (int)state.type, state.value,
                LutName.GetValue(state) as string ?? string.Empty);
        }

        private static List<SwitchableWeatherWire> CaptureSwitchable(List<SwitchableWeatherState> line)
        {
            var result = new List<SwitchableWeatherWire>();
            foreach (SwitchableWeatherState state in line)
                result.Add(new SwitchableWeatherWire(state.preset_name ?? string.Empty, CaptureBase(state),
                    state.do_dec_now, state.start_removing_time, state.t_dec));
            return result;
        }

        public bool TryPrepare(WeatherSnapshot snapshot, out Prepared prepared)
        {
            prepared = null;
            if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !NativeWeatherRecordSchemaCovered() || !IsStillCurrent()) return false;
            var candidate = new Prepared(this, snapshot);
            if (!IsStillCurrent()) return false;
            prepared = candidate;
            return true;
        }

        public bool TryPreparePresentation(WeatherSnapshot snapshot, out Prepared prepared)
        {
            prepared = null;
            if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !NativeWeatherRecordSchemaCovered() ||
                !IsStillCurrent() || !MatchesPresentationContext(snapshot)) return false;
            var candidate = new Prepared(this, snapshot, presentationOnly: true);
            if (!IsStillCurrent()) return false;
            prepared = candidate;
            return true;
        }

        internal sealed class Prepared
        {
            private readonly WeatherSnapshotState target;
            private readonly WeatherSnapshot snapshot;
            private readonly bool sameContext, presentationOnly;
            private readonly List<SwitchableWeatherState> nature, local;
            private readonly List<ForcedWeatherState> forced;
            private readonly List<LUTAtom> luts;
            private readonly List<SmartWeatherState.SerializedWeatherState> serialized;
            private readonly SmartWeatherState[] serializedTargets, scalarTargets;
            private readonly int[] serializedTargetIndexes, scalarTargetIndexes;
            private readonly string[] targetNames;
            private readonly SmartWeatherState.WeatherType[] targetTypes;
            private readonly SmartController[] targetControllers;
            private readonly SerializedWeatherEvidence[] serializedEvidence;
            private readonly List<Texture2D> loadedTextures = new List<Texture2D>();
            private readonly List<string> loadedTextureNames = new List<string>();
            private WeatherSharedProjection sharedProjection;
            private bool serializedPublished;
            public bool IncludesPresentation => sameContext;

            internal Prepared(WeatherSnapshotState target, WeatherSnapshot snapshot, bool presentationOnly = false)
            {
                this.target = target; this.snapshot = snapshot;
                this.presentationOnly = presentationOnly;
                sameContext = target.MatchesPresentationContext(snapshot);
                if (presentationOnly && !sameContext) throw new InvalidOperationException("Weather presentation context does not match.");
                // Replaying presentation must not even resolve stale shared-line
                // assets: only the full, sequenced receive owns those timelines.
                if (!presentationOnly)
                    nature = BuildSwitchable(snapshot.NatureWeatherLine);
                local = BuildSwitchable(snapshot.LocalWeatherLine);
                if (!presentationOnly)
                {
                    forced = new List<ForcedWeatherState>();
                    foreach (ForcedWeatherWire item in snapshot.ForcedWeatherLine)
                    {
                        var state = new ForcedWeatherState((SmartWeatherState.WeatherType)item.BaseState.Type,
                            LoadTexture(item.BaseState.LutTextureName, item.BaseState.Type == (int)SmartWeatherState.WeatherType.LUT),
                            item.BaseState.Value, item.BaseState.StartTime, item.BaseState.AttackTime, item.FlatTime, item.DecTime);
                        PreserveResourceKey(state, item.BaseState.LutTextureName);
                        forced.Add(state);
                    }
                }
                luts = new List<LUTAtom>();
                foreach (LutAtomWire atom in snapshot.LutLine)
                    luts.Add(new LUTAtom { lut_name = atom.LutName, value = atom.Value, lut_texture = LoadTexture(atom.LutName, true) });
                serialized = new List<SmartWeatherState.SerializedWeatherState>();
                serializedTargets = new SmartWeatherState[snapshot.SerializedStates.Count];
                serializedTargetIndexes = new int[snapshot.SerializedStates.Count];
                serializedEvidence = new SerializedWeatherEvidence[snapshot.SerializedStates.Count];
                targetNames = new string[target.stateObjects.Length];
                targetTypes = new SmartWeatherState.WeatherType[target.stateObjects.Length];
                targetControllers = new SmartController[target.stateObjects.Length];
                for (int i = 0; i < target.stateObjects.Length; i++)
                {
                    targetNames[i] = target.stateObjects[i].name;
                    targetTypes[i] = target.stateObjects[i].type;
                    targetControllers[i] = target.controllers[i];
                }
                var mapped = new HashSet<SmartWeatherState>();
                for (int i = 0; i < serializedTargets.Length; i++)
                {
                    SerializedWeatherStateWire item = snapshot.SerializedStates[i];
                    SmartWeatherState selected = null;
                    int selectedIndex = -1;
                    for (int targetIndex = 0; targetIndex < target.stateObjects.Length; targetIndex++)
                    {
                        SmartWeatherState state = target.stateObjects[targetIndex];
                        if (string.Equals(state.name, item.Name, StringComparison.Ordinal) && (int)state.type == item.Type)
                        {
                            if (selected != null) throw new InvalidOperationException("Ambiguous native weather state.");
                            selected = state;
                            selectedIndex = targetIndex;
                        }
                    }
                    if (selected == null || !mapped.Add(selected)) throw new InvalidOperationException("Weather snapshot cannot map every native state exactly.");
                    serializedTargets[i] = selected;
                    serializedTargetIndexes[i] = selectedIndex;
                    var nativeState = new SmartWeatherState.SerializedWeatherState
                    {
                        name = item.Name, type = (SmartWeatherState.WeatherType)item.Type, value = item.Value,
                        forced_value = item.ForcedValue,
                        nature_value = presentationOnly ? target.Snapshot.Scalars[Array.IndexOf(target.stateObjects, selected)].NatureValue : item.NatureValue,
                        controller_value = item.ControllerValue,
                        cur_amount = item.CurrentAmount, max = item.Max, speed = item.Speed,
                        enabled = item.Enabled, previously_enabled = item.PreviouslyEnabled
                    };
                    serialized.Add(nativeState);
                    serializedEvidence[i] = new SerializedWeatherEvidence(nativeState);
                }
                scalarTargets = new SmartWeatherState[snapshot.Scalars.Count];
                scalarTargetIndexes = new int[snapshot.Scalars.Count];
                if (mapped.Count != target.stateObjects.Length || scalarTargets.Length != target.stateObjects.Length)
                    throw new InvalidOperationException("Weather snapshot does not cover the complete native state set.");
                for (int i = 0; i < scalarTargets.Length; i++)
                {
                    for (int targetIndex = 0; targetIndex < target.stateObjects.Length; targetIndex++)
                    {
                        SmartWeatherState state = target.stateObjects[targetIndex];
                        if ((int)state.type == snapshot.Scalars[i].Type)
                        {
                            if (scalarTargets[i] != null) throw new InvalidOperationException("Ambiguous scalar target.");
                            scalarTargets[i] = state;
                            scalarTargetIndexes[i] = targetIndex;
                        }
                    }
                    if (scalarTargets[i] == null) throw new InvalidOperationException("Missing scalar target.");
                }
                if (new HashSet<SmartWeatherState>(scalarTargets).Count != target.stateObjects.Length)
                    throw new InvalidOperationException("Weather snapshot repeats a scalar target.");
                if (!presentationOnly)
                    foreach (WeatherScalar scalar in snapshot.Scalars)
                        foreach (SerializedWeatherStateWire item in snapshot.SerializedStates)
                            if (scalar.Type == item.Type && !WeatherSharedProjection.Equal(scalar.NatureValue, item.NatureValue))
                                throw new InvalidOperationException("Weather snapshot disagrees about shared nature state.");
            }

            internal bool Apply(Func<bool> isStillAuthorized)
            {
                if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !NativeWeatherRecordSchemaCovered() ||
                    !IsAuthorized(isStillAuthorized) || !target.IsStillCurrent() || !PreparedRecordInstancesCurrent() ||
                    !PreparedSharedContentsMatch()) return false;
                EnvironmentEngine env = target.env;
                if (!presentationOnly)
                {
                    env.data.nature_weather_line = nature;
                    env.data.forced_weather_line = forced;
                    // Timelines interpolate from nature_value. Copy it even indoors
                    // so an empty clear-weather timeline does not retain old rain.
                    for (int i = 0; i < scalarTargets.Length; i++)
                        if (snapshot.Scalars[i].Type != (int)SmartWeatherState.WeatherType.LUT)
                            scalarTargets[i].nature_value = snapshot.Scalars[i].NatureValue;
                }
                // Freeze our known publication before any native presentation or
                // authorization callback. Never adopt a callback's arbitrary
                // result by recapturing it as successful shared weather.
                sharedProjection = WeatherSharedProjection.Capture(env);
                if (sameContext)
                {
                    env.weather_is_forced = snapshot.WeatherIsForced;
                    env.data.local_weather_line = local;
                    env.data.lut_line = luts;
                    env.data.serialized_states = serialized;
                    serializedPublished = true;
                    for (int i = 0; i < serializedTargets.Length; i++)
                    {
                        if (!IsAuthorized(isStillAuthorized)) return false;
                        // The published native list is mutable. Give the sink a
                        // fresh value copied from private admitted evidence only
                        // after proving the list and target map still match.
                        serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());
                        if (!IsAuthorized(isStillAuthorized)) return false;
                    }
                }
                if (!IsAuthorized(isStillAuthorized)) return false;
                var evaluatedProjection = sharedProjection.PredictEvaluation();
                env.UpdateWeather();
                sharedProjection = evaluatedProjection;
                if (!IsAuthorized(isStillAuthorized)) return false;
                if (sameContext && env.data.state != EnvironmentEngine.State.Inside)
                    for (int i = 0; i < scalarTargets.Length; i++)
                    {
                        SmartWeatherState state = scalarTargets[i];
                        if (state.type == SmartWeatherState.WeatherType.LUT) continue;
                        state.max = snapshot.Scalars[i].Max; state.speed = snapshot.Scalars[i].Speed;
                        state.SetValueImmediate(Mathf.Clamp(state.value, 0f, state.max > 0f ? state.max : 5f));
                        if (!IsAuthorized(isStillAuthorized)) return false;
                    }
                return true;
            }

            private bool IsAuthorized(Func<bool> isStillAuthorized)
            {
                // The callback may replace native instances or destroy an asset.
                // Always finish with our own passive check before continuing.
                return IsContextCurrent() && target.HasCurrentNativeRecordInstances() && PreparedRecordInstancesCurrent() &&
                    isStillAuthorized != null && isStillAuthorized() && IsContextCurrent() &&
                    target.HasCurrentNativeRecordInstances() && PreparedRecordInstancesCurrent();
            }

            public bool IsContextCurrent()
            {
                if (!target.IsContextCurrent() || !PreparedRecordInstancesCurrent()) return false;
                for (int i = 0; i < loadedTextures.Count; i++)
                    if (loadedTextures[i] == null ||
                        !string.Equals(loadedTextures[i].name, loadedTextureNames[i], StringComparison.Ordinal)) return false;
                return sharedProjection == null || sharedProjection.IsCurrent();
            }

            private bool PreparedSharedContentsMatch()
            {
                if (presentationOnly) return true;
                if (nature.Count != snapshot.NatureWeatherLine.Count || forced.Count != snapshot.ForcedWeatherLine.Count) return false;
                for (int i = 0; i < nature.Count; i++)
                {
                    SwitchableWeatherState actual = nature[i];
                    SwitchableWeatherWire expected = snapshot.NatureWeatherLine[i];
                    if (actual == null || !MatchesBase(actual, expected.BaseState) ||
                        !string.Equals(actual.preset_name, expected.PresetName, StringComparison.Ordinal) ||
                        actual.do_dec_now != expected.DoDecNow || !WeatherSharedProjection.Equal(actual.start_removing_time, expected.StartRemovingTime) ||
                        !WeatherSharedProjection.Equal(actual.t_dec, expected.DecTime)) return false;
                }
                for (int i = 0; i < forced.Count; i++)
                {
                    ForcedWeatherState actual = forced[i];
                    ForcedWeatherWire expected = snapshot.ForcedWeatherLine[i];
                    if (actual == null || !MatchesBase(actual, expected.BaseState) ||
                        !WeatherSharedProjection.Equal(actual.t_flat, expected.FlatTime) || !WeatherSharedProjection.Equal(actual.t_dec, expected.DecTime)) return false;
                }
                return true;
            }

            private bool PreparedRecordInstancesCurrent()
            {
                if (!((presentationOnly ? nature == null : nature != null && ExactRecordList(nature)) &&
                    local != null && ExactRecordList(local) &&
                    (presentationOnly ? forced == null : forced != null && ExactRecordList(forced)) &&
                    luts != null && ExactRecordList(luts) && serialized != null &&
                    serialized.Count == serializedTargets.Length && PreparedSerializedContentsMatch() &&
                    PreparedTargetMappingCurrent())) return false;
                return !serializedPublished || ReferenceEquals(target.data.serialized_states, serialized);
            }

            private bool PreparedSerializedContentsMatch()
            {
                if (serialized == null || serializedEvidence == null || serialized.Count != serializedEvidence.Length) return false;
                for (int i = 0; i < serializedEvidence.Length; i++)
                    if (serializedEvidence[i] == null || !serializedEvidence[i].Matches(serialized[i])) return false;
                return true;
            }

            private bool PreparedTargetMappingCurrent()
            {
                if (targetNames == null || targetTypes == null || targetControllers == null ||
                    targetNames.Length != target.stateObjects.Length || targetTypes.Length != target.stateObjects.Length ||
                    targetControllers.Length != target.stateObjects.Length || serializedTargetIndexes == null ||
                    serializedTargetIndexes.Length != serializedTargets.Length || scalarTargets == null ||
                    scalarTargets.Length != snapshot.Scalars.Count || scalarTargetIndexes == null ||
                    scalarTargetIndexes.Length != scalarTargets.Length) return false;
                for (int i = 0; i < target.stateObjects.Length; i++)
                {
                    SmartWeatherState state = target.stateObjects[i];
                    if (state == null || targetControllers[i] == null ||
                        !ReferenceEquals(target.controllers[i], targetControllers[i]) ||
                        !ReferenceEquals(state.controller, targetControllers[i]) ||
                        !string.Equals(state.name, targetNames[i], StringComparison.Ordinal) || state.type != targetTypes[i]) return false;
                }
                for (int i = 0; i < serializedTargets.Length; i++)
                {
                    int targetIndex = serializedTargetIndexes[i];
                    SerializedWeatherStateWire expected = snapshot.SerializedStates[i];
                    if (targetIndex < 0 || targetIndex >= target.stateObjects.Length ||
                        !ReferenceEquals(serializedTargets[i], target.stateObjects[targetIndex]) ||
                        !string.Equals(targetNames[targetIndex], expected.Name, StringComparison.Ordinal) ||
                        (int)targetTypes[targetIndex] != expected.Type) return false;
                    for (int prior = 0; prior < i; prior++)
                        if (serializedTargetIndexes[prior] == targetIndex) return false;
                }
                for (int i = 0; i < scalarTargets.Length; i++)
                {
                    int targetIndex = scalarTargetIndexes[i];
                    if (targetIndex < 0 || targetIndex >= target.stateObjects.Length ||
                        (int)targetTypes[targetIndex] != snapshot.Scalars[i].Type ||
                        !ReferenceEquals(scalarTargets[i], target.stateObjects[targetIndex])) return false;
                    for (int prior = 0; prior < i; prior++)
                        if (scalarTargetIndexes[prior] == targetIndex) return false;
                }
                return true;
            }

            private sealed class SerializedWeatherEvidence
            {
                private readonly string name;
                private readonly SmartWeatherState.WeatherType type;
                private readonly float controllerValue, value, forcedValue, natureValue, currentAmount, speed, max;
                private readonly bool enabled, previouslyEnabled;

                internal SerializedWeatherEvidence(SmartWeatherState.SerializedWeatherState state)
                {
                    name = state.name; type = state.type; controllerValue = state.controller_value;
                    value = state.value; forcedValue = state.forced_value; natureValue = state.nature_value;
                    currentAmount = state.cur_amount; speed = state.speed; max = state.max;
                    enabled = state.enabled; previouslyEnabled = state.previously_enabled;
                }

                internal bool Matches(SmartWeatherState.SerializedWeatherState state) =>
                    string.Equals(state.name, name, StringComparison.Ordinal) && state.type == type &&
                    WeatherSharedProjection.Equal(state.controller_value, controllerValue) &&
                    WeatherSharedProjection.Equal(state.value, value) &&
                    WeatherSharedProjection.Equal(state.forced_value, forcedValue) &&
                    WeatherSharedProjection.Equal(state.nature_value, natureValue) &&
                    WeatherSharedProjection.Equal(state.cur_amount, currentAmount) &&
                    WeatherSharedProjection.Equal(state.speed, speed) &&
                    WeatherSharedProjection.Equal(state.max, max) &&
                    state.enabled == enabled && state.previously_enabled == previouslyEnabled;

                internal SmartWeatherState.SerializedWeatherState ToNative() => new SmartWeatherState.SerializedWeatherState
                {
                    name = name, type = type, controller_value = controllerValue, value = value,
                    forced_value = forcedValue, nature_value = natureValue, cur_amount = currentAmount,
                    speed = speed, max = max, enabled = enabled, previously_enabled = previouslyEnabled
                };
            }

            private static bool MatchesBase(WeatherStateBase actual, WeatherBaseWire expected)
            {
                Texture2D texture = LutCache.GetValue(actual) as Texture2D;
                return (int)actual.type == expected.Type && WeatherSharedProjection.Equal(actual.t_start, expected.StartTime) &&
                    WeatherSharedProjection.Equal(actual.t_atk, expected.AttackTime) && WeatherSharedProjection.Equal(actual.value, expected.Value) &&
                    string.Equals(LutName.GetValue(actual) as string ?? string.Empty, expected.LutTextureName, StringComparison.Ordinal) &&
                    string.Equals(LutCacheName.GetValue(actual) as string ?? string.Empty, expected.LutTextureName, StringComparison.Ordinal) &&
                    (string.IsNullOrEmpty(expected.LutTextureName) ? ReferenceEquals(texture, null) : texture != null);
            }

            private List<SwitchableWeatherState> BuildSwitchable(IList<SwitchableWeatherWire> line)
            {
                var result = new List<SwitchableWeatherState>(line.Count);
                foreach (SwitchableWeatherWire item in line)
                {
                    var state = new SwitchableWeatherState
                    {
                        preset_name = item.PresetName, t_start = item.BaseState.StartTime, t_atk = item.BaseState.AttackTime,
                        type = (SmartWeatherState.WeatherType)item.BaseState.Type, value = item.BaseState.Value,
                        lut_texture = LoadTexture(item.BaseState.LutTextureName, item.BaseState.Type == (int)SmartWeatherState.WeatherType.LUT),
                        do_dec_now = item.DoDecNow, start_removing_time = item.StartRemovingTime, t_dec = item.DecTime
                    };
                    PreserveResourceKey(state, item.BaseState.LutTextureName);
                    result.Add(state);
                }
                return result;
            }

            private static void PreserveResourceKey(WeatherStateBase state, string key)
            {
                // Native texture setters copy Texture.name, which need not be
                // the Resources.Load key (for example, a path or alias). Keep
                // the received lookup key and its resolved cache paired exactly.
                LutName.SetValue(state, key);
                LutCacheName.SetValue(state, key);
            }

            private Texture2D LoadTexture(string name, bool required)
            {
                if (string.IsNullOrEmpty(name))
                {
                    if (required) throw new InvalidOperationException("Required LUT asset name is absent.");
                    return null;
                }
                Texture2D texture = Resources.Load<Texture2D>(name);
                if (!NativeWeatherRecordSchemaCovered() || !target.IsStillCurrent())
                    throw new InvalidOperationException("Native weather changed during LUT resource resolution.");
                if (texture == null) throw new InvalidOperationException("Required LUT asset is unavailable.");
                loadedTextures.Add(texture);
                loadedTextureNames.Add(texture.name);
                return texture;
            }
        }

        private bool HasCurrentNativeRecordInstances() => NativeWeatherRecordInstancesCurrent(data);
    }
}
