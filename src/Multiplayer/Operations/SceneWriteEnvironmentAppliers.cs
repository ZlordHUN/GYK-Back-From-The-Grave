using System;
using System.Collections.Generic;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's environment and weather state that the scene write appliers change (slice d-cov5w, notes CS and DW).
    /// The game implements it on the host's own save and engine, and each method calls the same native method the node
    /// calls, so the host's weather stream carries the change to every machine. A guest sends a write only when no
    /// temporary environment is held on its machine (<see cref="Multiplayer.EnvironmentHold"/>), so every write that
    /// reaches the host is a lasting one. The tests supply a fake that records the calls.
    /// </summary>
    internal interface ISceneWriteEnvironment
    {
        /// <summary>GameSave.SetEnvironmentPreset(name) on the host's save. False, with no change, when the preset does not load.</summary>
        bool TrySetPreset(string presetName);

        /// <summary>EnvironmentEngine.ChangeEnvironment(tag) on the host. False, with no change, when the host has no engine.</summary>
        bool TryChangeEnvironment(string teleportTag);

        /// <summary>EnvironmentEngine.SetEngineGlobalState(state) on the host. False when the host has no engine.</summary>
        bool TrySetGlobalState(string stateName);

        /// <summary>EnvironmentEngine.weather_is_forced = !enableWeather on the host. False when the host has no engine.</summary>
        bool TrySetWeatherForcedFlag(bool enableWeather);

        /// <summary>The forced values of the rain, wind and fog states on the host, as Flow_SetWeatherForced writes them. False when no engine runs.</summary>
        bool TrySetWeatherForced(float rain, float wind, float fog);

        /// <summary>The host's local weather lines of a preset from a start time, as Flow_AddLocalWeatherState adds them. False when the preset is unknown.</summary>
        bool TryAddLocalWeatherState(string presetName, float startTime);

        /// <summary>The host's local weather line removal of Flow_RemoveLocalWeatherState. False when the preset is unknown.</summary>
        bool TryRemoveLocalWeatherState(string presetName, float startTime, float decSeconds);

        /// <summary>
        /// EnvironmentEngine.AddForcedWeatherState(new ForcedWeatherState(...)) on the host. The LUT texture is the asset of
        /// <paramref name="lutAssetName"/>, resolved on the host; false, with no change, when the engine or that asset is missing.
        /// The three times are in seconds and convert as the node converts them (TimeOfDay.FromSecondsToTimeK).
        /// </summary>
        bool TryAddForcedWeatherState(string weatherType, string lutAssetName, float value, float startTime,
            float atkSeconds, float flatSeconds, float decSeconds);
    }

    /// <summary>
    /// The scene.write:v1 families of the environment and weather nodes (slice d-cov5w). Each kind's literal ports are the
    /// node's own input names, and each one is a computed name, so the host checks the value the guest used against the
    /// applier's own rules, and against the node's literal when the node has one (the same rule as Flow_CampMusic).
    /// Flow_StoreEnvironmentPreset and Flow_LoadSubscene are not here: they are presentation kinds (see the coverage table).
    /// Flow_AddForcedWeatherState (slice g-weather, note EW) is here: the request carries the node's own values and the
    /// LUT texture's asset name, never its texture data. The host resolves the name as the weather snapshot does.
    /// </summary>
    internal static class SceneWriteEnvironmentAppliers
    {
        public const string SetPresetKind = "Flow_SetEnvironmentPreset";
        public const string ChangeEnvironmentKind = "Flow_ChangeEnvironment";
        public const string SetGlobalStateKind = "Flow_SetWeatherGlobalState";
        public const string DisableWeatherKind = "Flow_DisableWeather";
        public const string SetWeatherForcedKind = "Flow_SetWeatherForced";
        public const string AddLocalWeatherKind = "Flow_AddLocalWeatherState";
        public const string RemoveLocalWeatherKind = "Flow_RemoveLocalWeatherState";
        public const string AddForcedWeatherKind = "Flow_AddForcedWeatherState";

        public const string PresetPort = "Preset name";
        public const string TeleportTagPort = "teleport tag";
        public const string StatePort = "state";
        public const string EnableWeatherPort = "Enable weather";
        public const string RainPort = "Rain";
        public const string WindPort = "Wind";
        public const string FogPort = "Fog";
        public const string WeatherPresetPort = "preset name";
        public const string StartTimePort = "start time (in days)";
        public const string DecTimePort = "dec time (sec)";
        public const string ForcedTypePort = "type";
        public const string ForcedLutPort = "lut_texture";
        public const string ForcedValuePort = "value";
        public const string ForcedStartPort = "start_time (Time K)";
        public const string ForcedAtkPort = "atk_time (sec)";
        public const string ForcedFlatPort = "flat_time (sec)";
        public const string ForcedDecPort = "dec_time (sec)";

        /// <summary>The largest forced value a request may carry. It is the native clamp's own fallback (SetValueImmediate, state.max of 0 means 5).</summary>
        public const float MaximumForcedValue = 5f;

        /// <summary>The smallest forced start time. The node refuses a start below 1 (its own "wrong start time" check).</summary>
        public const float MinimumForcedStartTime = 1f;

        /// <summary>The largest start time a request may carry, in game days. A chosen bound, far above any shipped start time.</summary>
        public const float MaximumStartTime = 100000f;

        /// <summary>The largest removal time a request may carry, in seconds. A chosen bound; the node's own values are a few minutes.</summary>
        public const float MaximumDecSeconds = 3600f;

        public const int MaximumNameLength = 64;

        /// <summary>The weather types of SmartWeatherState.WeatherType, matched exactly.</summary>
        public static readonly string[] WeatherTypeNames = { "Rain", "Fog", "Wind", "LUT" };

        /// <summary>The environment and weather kinds that the scene lane carries (their writes are sent only while no hold is open).</summary>
        public static readonly string[] Kinds =
        {
            SetPresetKind, ChangeEnvironmentKind, SetGlobalStateKind, DisableWeatherKind, SetWeatherForcedKind,
            AddLocalWeatherKind, RemoveLocalWeatherKind, AddForcedWeatherKind,
        };

        /// <summary>The state names of EnvironmentEngine.State, exactly as the node index formats them.</summary>
        public static readonly string[] StateNames = { "RealTime", "Inside" };

        /// <summary>True for one of the environment and weather kinds.</summary>
        public static bool IsEnvironmentKind(string kind) => kind != null && Array.IndexOf(Kinds, kind) >= 0;

        /// <summary>
        /// True when a write of this kind goes to the scene lane now (note DW): an environment kind, and no temporary environment is
        /// held on the guest's machine. A held write is the scene's own temporary change, and it stays local.
        /// </summary>
        public static bool SendsLasting(string kind, bool held) => !held && IsEnvironmentKind(kind);

        /// <summary>The literal ports of a kind, in the order the guest sends them. Empty for a kind that is not here.</summary>
        public static string[] PortsOf(string kind)
        {
            switch (kind)
            {
                case SetPresetKind: return new[] { PresetPort };
                case ChangeEnvironmentKind: return new[] { TeleportTagPort };
                case SetGlobalStateKind: return new[] { StatePort };
                case DisableWeatherKind: return new[] { EnableWeatherPort };
                case SetWeatherForcedKind: return new[] { RainPort, WindPort, FogPort };
                case AddLocalWeatherKind: return new[] { WeatherPresetPort, StartTimePort };
                case RemoveLocalWeatherKind: return new[] { WeatherPresetPort, StartTimePort, DecTimePort };
                case AddForcedWeatherKind:
                    return new[] { ForcedTypePort, ForcedLutPort, ForcedValuePort, ForcedStartPort, ForcedAtkPort, ForcedFlatPort, ForcedDecPort };
                default: return new string[0];
            }
        }

        /// <summary>A preset or weather preset name: empty, or 1 to 64 letters, digits or underscores.</summary>
        public static bool IsNameShape(string name)
        {
            if (name == null || name.Length > MaximumNameLength)
                return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }
            return true;
        }

        /// <summary>A teleport tag in the native form tp_name_suffix: three or more parts, the first is "tp", and every part is a name.</summary>
        public static bool TryParseTeleportTag(string tag, out string[] parts)
        {
            parts = null;
            if (string.IsNullOrEmpty(tag))
                return false;
            string[] split = tag.Split('_');
            if (split.Length < 3 || split[0] != "tp")
                return false;
            foreach (string part in split)
                if (part.Length == 0 || !IsNameShape(part))
                    return false;
            parts = split;
            return true;
        }

        /// <summary>A state name of EnvironmentEngine.State, matched exactly.</summary>
        public static bool IsStateName(string name)
        {
            return Array.IndexOf(StateNames, name) >= 0;
        }

        /// <summary>A forced value: a finite number from 0 to <see cref="MaximumForcedValue"/>.</summary>
        public static bool IsForcedValue(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f && value <= MaximumForcedValue;
        }

        /// <summary>A start time: a finite number from 0 to <see cref="MaximumStartTime"/>. Zero means the game's current time, as the node reads it.</summary>
        public static bool IsStartTime(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f && value <= MaximumStartTime;
        }

        /// <summary>A removal time in seconds: a finite number from 0 to <see cref="MaximumDecSeconds"/>.</summary>
        public static bool IsDecSeconds(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f && value <= MaximumDecSeconds;
        }

        /// <summary>A weather type name of SmartWeatherState.WeatherType, matched exactly.</summary>
        public static bool IsWeatherTypeName(string name)
        {
            return name != null && Array.IndexOf(WeatherTypeNames, name) >= 0;
        }

        /// <summary>
        /// A LUT asset name: 1 to 64 printable ASCII characters with no leading or trailing space. The game's own LUT names
        /// contain apostrophes, spaces and "#", so this is wider than <see cref="IsNameShape"/>. Whether the asset exists is
        /// the host's check, not this one.
        /// </summary>
        public static bool IsLutAssetName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaximumNameLength || name[0] == ' ' || name[name.Length - 1] == ' ')
                return false;
            foreach (char c in name)
                if (c < 0x20 || c > 0x7E)
                    return false;
            return true;
        }

        /// <summary>A forced start time: a finite number from <see cref="MinimumForcedStartTime"/> to <see cref="MaximumStartTime"/>.</summary>
        public static bool IsForcedStartTime(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= MinimumForcedStartTime && value <= MaximumStartTime;
        }

        /// <summary>A finite float written in the invariant culture, read from a request.</summary>
        public static bool TryReadFloat(SceneWriteValues v, string name, out float value)
        {
            value = 0f;
            return v.TryText(name, out string text, out _) &&
                float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Registers the seven environment and weather families. Every applier checks its values before the call, and
        /// the call itself runs once per applied write. False when a kind is already registered.
        /// </summary>
        public static bool Register(SceneWriteApplierRegistry registry, ISceneWriteEnvironment env)
        {
            if (registry == null || env == null)
                return false;
            bool ok = true;

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(SetPresetKind, new[] { PresetPort }, v =>
            {
                // An empty name is the native "no preset". A name that does not load is refused by the host's own load.
                if (!v.TryGet(PresetPort, out string name, out _) || !IsNameShape(name))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TrySetPreset(name) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(ChangeEnvironmentKind, new[] { TeleportTagPort }, v =>
            {
                if (!v.TryText(TeleportTagPort, out string tag, out _) || !TryParseTeleportTag(tag, out _))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TryChangeEnvironment(tag) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(SetGlobalStateKind, new[] { StatePort }, v =>
            {
                if (!v.TryText(StatePort, out string state, out _) || !IsStateName(state))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TrySetGlobalState(state) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(DisableWeatherKind, new[] { EnableWeatherPort }, v =>
            {
                if (!v.TryFlag(EnableWeatherPort, out bool enable))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TrySetWeatherForcedFlag(enable) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(SetWeatherForcedKind, new[] { RainPort, WindPort, FogPort }, v =>
            {
                if (!TryReadFloat(v, RainPort, out float rain) || !TryReadFloat(v, WindPort, out float wind) ||
                    !TryReadFloat(v, FogPort, out float fog) || !IsForcedValue(rain) || !IsForcedValue(wind) || !IsForcedValue(fog))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TrySetWeatherForced(rain, wind, fog) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(AddLocalWeatherKind, new[] { WeatherPresetPort, StartTimePort }, v =>
            {
                if (!v.TryText(WeatherPresetPort, out string preset, out _) || !IsNameShape(preset) || preset.Length == 0 ||
                    !TryReadFloat(v, StartTimePort, out float start) || !IsStartTime(start))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TryAddLocalWeatherState(preset, start) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(RemoveLocalWeatherKind,
                new[] { WeatherPresetPort, StartTimePort, DecTimePort }, v =>
            {
                if (!v.TryText(WeatherPresetPort, out string preset, out _) || !IsNameShape(preset) || preset.Length == 0 ||
                    !TryReadFloat(v, StartTimePort, out float start) || !IsStartTime(start) ||
                    !TryReadFloat(v, DecTimePort, out float dec) || !IsDecSeconds(dec))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TryRemoveLocalWeatherState(preset, start, dec) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(AddForcedWeatherKind,
                new[] { ForcedTypePort, ForcedLutPort, ForcedValuePort, ForcedStartPort, ForcedAtkPort, ForcedFlatPort, ForcedDecPort }, v =>
            {
                // Each value is checked before the one call: the value from 0 to 5 and the start of at least 1 (the node's own bounds),
                // and the times from 0 to 3600 seconds (the chosen bound). Any failure is refused with no call.
                if (!v.TryText(ForcedTypePort, out string type, out _) || !IsWeatherTypeName(type) ||
                    !v.TryText(ForcedLutPort, out string lut, out _) || !IsLutAssetName(lut) ||
                    !TryReadFloat(v, ForcedValuePort, out float value) || !IsForcedValue(value) ||
                    !TryReadFloat(v, ForcedStartPort, out float start) || !IsForcedStartTime(start) ||
                    !TryReadFloat(v, ForcedAtkPort, out float atk) || !IsDecSeconds(atk) ||
                    !TryReadFloat(v, ForcedFlatPort, out float flat) || !IsDecSeconds(flat) ||
                    !TryReadFloat(v, ForcedDecPort, out float dec) || !IsDecSeconds(dec))
                    return SceneWriteWire.ApplierRefusedCode;
                return env.TryAddForcedWeatherState(type, lut, value, start, atk, flat, dec)
                    ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));

            return ok;
        }
    }
}
