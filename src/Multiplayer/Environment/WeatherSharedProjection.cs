using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Exact shared-weather publication evidence. Predicts only the native
    /// nature timeline and forced-entry expiry, not rendered local weather.
    /// No native callbacks, asset loading, clock writes or rollback occur here.
    /// </summary>
    internal sealed class WeatherSharedProjection
    {
        private const BindingFlags PrivateFields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo LutName = typeof(WeatherStateBase).GetField("_lut_texture_name", PrivateFields);
        private static readonly FieldInfo LutCacheName = typeof(WeatherStateBase).GetField("_cached_lut_texture_name", PrivateFields);
        private static readonly FieldInfo LutCache = typeof(WeatherStateBase).GetField("_lut_texture", PrivateFields);

        private readonly MainGame game;
        private readonly GameSave save;
        private readonly TimeOfDay clock;
        private readonly EnvironmentEngine env;
        private readonly EnvironmentEngine.EnvironmentEngineData data;
        private readonly int day;
        private readonly float rawTime, gameTime;
        private readonly List<SwitchableWeatherState> nature;
        private readonly List<ForcedWeatherState> forced;
        private readonly SwitchableEntry[] natureItems;
        private readonly ForcedEntry[] forcedItems;
        private readonly SmartWeatherState[] states;
        private readonly ScalarEntry[] scalars;

        private WeatherSharedProjection(EnvironmentEngine environment)
        {
            if (!WeatherSnapshotState.NativeWeatherRecordSchemaCovered())
                throw new InvalidOperationException("Native weather record schema is not covered.");
            game = MainGame.me; save = game?.save; clock = TimeOfDay.me;
            env = environment; data = env?.data;
            if (!MainGame.game_started || game == null || save == null || clock == null || env == null ||
                !ReferenceEquals(EnvironmentEngine.me, env) || data == null ||
                !WeatherSnapshotState.NativeWeatherRecordInstancesCurrent(data) || env.states == null ||
                data.nature_weather_line == null || data.forced_weather_line == null ||
                LutName == null || LutCacheName == null || LutCache == null)
                throw new InvalidOperationException("Shared weather is not initialized.");
            day = save.day; rawTime = clock.time_of_day;
            // Native MainGame.game_time is day + GetTimeK(), and GetTimeK is
            // exactly (time_of_day + 1f) / 2f. Read fields to keep checks passive.
            gameTime = (float)day + (rawTime + 1f) / 2f;
            RequireFinite(rawTime); RequireFinite(gameTime);
            nature = data.nature_weather_line; forced = data.forced_weather_line;
            if (nature.Count > WeatherSnapshotCodec.MaxEntries || forced.Count > WeatherSnapshotCodec.MaxEntries ||
                env.states.Length > WeatherSnapshotCodec.WeatherTypeCount)
                throw new InvalidOperationException("Shared weather exceeds its bounded projection.");
            natureItems = new SwitchableEntry[nature.Count];
            var seenNature = new HashSet<SwitchableWeatherState>();
            for (int i = 0; i < natureItems.Length; i++)
            {
                if (nature[i] == null || !seenNature.Add(nature[i]))
                    throw new InvalidOperationException("Shared nature entries are null or aliased.");
                natureItems[i] = new SwitchableEntry(nature[i]);
            }
            forcedItems = new ForcedEntry[forced.Count];
            var seenForced = new HashSet<ForcedWeatherState>();
            for (int i = 0; i < forcedItems.Length; i++)
            {
                if (forced[i] == null || !seenForced.Add(forced[i]))
                    throw new InvalidOperationException("Shared forced entries are null or aliased.");
                forcedItems[i] = new ForcedEntry(forced[i]);
            }
            states = env.states;
            scalars = new ScalarEntry[states.Length];
            var types = new HashSet<SmartWeatherState.WeatherType>();
            for (int i = 0; i < scalars.Length; i++)
            {
                if (states[i] == null || !types.Add(states[i].type))
                    throw new InvalidOperationException("Shared scalar targets are null or ambiguous.");
                scalars[i] = new ScalarEntry(states[i]);
            }
        }

        private WeatherSharedProjection(WeatherSharedProjection source, SwitchableEntry[] natureItems,
            ForcedEntry[] forcedItems, ScalarEntry[] scalars)
        {
            game = source.game; save = source.save; clock = source.clock; env = source.env; data = source.data;
            day = source.day; rawTime = source.rawTime; gameTime = source.gameTime;
            nature = source.nature; forced = source.forced; states = source.states;
            this.natureItems = natureItems; this.forcedItems = forcedItems; this.scalars = scalars;
        }

        internal static WeatherSharedProjection Capture(EnvironmentEngine env)
        {
            if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !WeatherSnapshotState.NativeWeatherRecordSchemaCovered())
                throw new InvalidOperationException("Weather wire or native record ownership is not covered.");
            var result = new WeatherSharedProjection(env);
            if (!result.IsCurrent()) throw new InvalidOperationException("Shared weather changed during capture.");
            return result;
        }

        internal bool IsCurrent()
        {
            if (!WeatherSnapshotCodec.EnsureWireFieldCoverage() || !WeatherSnapshotState.NativeWeatherRecordSchemaCovered() ||
                !WeatherSnapshotState.NativeWeatherRecordInstancesCurrent(data) || !MainGame.game_started || game == null || clock == null || env == null ||
                !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(TimeOfDay.me, clock) || !ReferenceEquals(EnvironmentEngine.me, env) ||
                !ReferenceEquals(env.data, data) || !ReferenceEquals(env.states, states) ||
                save.day != day || !Equal(clock.time_of_day, rawTime) ||
                !ReferenceEquals(data.nature_weather_line, nature) || nature.Count != natureItems.Length ||
                !ReferenceEquals(data.forced_weather_line, forced) || forced.Count != forcedItems.Length) return false;
            for (int i = 0; i < natureItems.Length; i++)
                if (!ReferenceEquals(nature[i], natureItems[i].Item) || !natureItems[i].IsCurrent()) return false;
            for (int i = 0; i < forcedItems.Length; i++)
                if (!ReferenceEquals(forced[i], forcedItems[i].Item) || !forcedItems[i].IsCurrent()) return false;
            for (int i = 0; i < scalars.Length; i++)
                if (!ReferenceEquals(states[i], scalars[i].State) || !scalars[i].IsCurrent()) return false;
            return true;
        }

        internal WeatherSharedProjection PredictEvaluation()
        {
            if (!IsCurrent()) throw new InvalidOperationException("Shared publication changed before weather evaluation.");
            var predictedNature = new List<SwitchableEntry>(natureItems);
            var predictedScalars = (ScalarEntry[])scalars.Clone();
            int index = 0;
            // Preserve native order and its early exit at the first future item;
            // sorting these entries would predict a different native operation.
            while (index < predictedNature.Count && predictedNature[index].Start <= gameTime)
            {
                SwitchableEntry item = predictedNature[index];
                bool attack = item.Removing <= 1f;
                if (!attack)
                {
                    if (item.Removing + item.Decay < gameTime)
                    {
                        predictedNature.RemoveAt(index);
                        continue;
                    }
                    if (!item.DoDecay && item.Removing < gameTime && item.Start + item.Attack > gameTime)
                    {
                        float attackK = (gameTime - item.Start) / item.Attack;
                        float removal = gameTime - (1f - attackK) * item.Decay;
                        RequireFinite(removal);
                        item = item.WithDecay(removal);
                        predictedNature[index] = item;
                    }
                    attack = !item.DoDecay && item.Removing >= gameTime;
                    if (!attack)
                    {
                        float decayK = (gameTime - item.Removing) / item.Decay;
                        ApplyNature(predictedScalars, item, decayK, decay: true);
                    }
                }
                if (attack)
                {
                    if (item.Start + item.Attack > gameTime)
                        ApplyNature(predictedScalars, item, (gameTime - item.Start) / item.Attack, decay: false);
                    else
                        ApplyNature(predictedScalars, item, 1f, decay: false, immediate: true);
                }
                index++;
            }
            var predictedForced = new List<ForcedEntry>();
            foreach (ForcedEntry item in forcedItems)
            {
                if (item.Start < gameTime)
                {
                    // Keep each strict native branch, including left-associated
                    // float sums and the equality boundary that removes an item.
                    if (item.Start + item.Attack > gameTime ||
                        item.Start + item.Attack + item.Flat > gameTime ||
                        item.Start + item.Attack + item.Flat + item.Decay > gameTime)
                    {
                        if (item.Type == SmartWeatherState.WeatherType.LUT) item.RequireResolvedLut();
                    }
                    else continue;
                }
                predictedForced.Add(item);
            }
            return new WeatherSharedProjection(this, predictedNature.ToArray(), predictedForced.ToArray(), predictedScalars);
        }

        private static void ApplyNature(ScalarEntry[] values, SwitchableEntry item, float amount, bool decay, bool immediate = false)
        {
            RequireFinite(amount);
            if (item.Type == SmartWeatherState.WeatherType.LUT)
            {
                item.RequireResolvedLut();
                return;
            }
            for (int i = 0; i < values.Length; i++)
                if (values[i].Type == item.Type)
                {
                    float result = immediate ? item.Value : decay
                        ? Lerp(item.Value, values[i].Nature, amount)
                        : Lerp(values[i].Nature, item.Value, amount);
                    RequireFinite(result);
                    values[i] = values[i].WithNature(result);
                    return;
                }
            throw new InvalidOperationException("Evaluated nature entry has no native scalar target.");
        }

        private static float Lerp(float a, float b, float amount)
        {
            // Exact Mathf.Lerp grammar, without a native helper invocation.
            float clamped = amount < 0f ? 0f : amount > 1f ? 1f : amount;
            return a + (b - a) * clamped;
        }

        private sealed class ScalarEntry
        {
            internal readonly SmartWeatherState State;
            internal readonly SmartWeatherState.WeatherType Type;
            internal readonly float Nature;
            private readonly string name;
            private readonly SmartController controller;
            internal ScalarEntry(SmartWeatherState state)
            {
                State = state; Type = state.type; Nature = state.nature_value; name = state.name; controller = state.controller;
                RequireType(Type); RequireFinite(Nature);
                if (controller == null) throw new InvalidOperationException("Shared weather controller is absent.");
            }
            private ScalarEntry(ScalarEntry source, float value)
            { State = source.State; Type = source.Type; Nature = value; name = source.name; controller = source.controller; }
            internal ScalarEntry WithNature(float value) => new ScalarEntry(this, value);
            internal bool IsCurrent() => State != null && controller != null && ReferenceEquals(State.controller, controller) &&
                State.type == Type && string.Equals(State.name, name, StringComparison.Ordinal) && Equal(State.nature_value, Nature);
        }

        private class BaseEntry
        {
            internal readonly WeatherStateBase Item;
            internal readonly float Start, Attack, Value;
            internal readonly SmartWeatherState.WeatherType Type;
            private readonly string lutName, cacheName, textureName;
            private readonly Texture2D texture;
            internal BaseEntry(WeatherStateBase item)
            {
                Item = item; Start = item.t_start; Attack = item.t_atk; Value = item.value; Type = item.type;
                RequireFinite(Start); RequireFinite(Attack); RequireFinite(Value); RequireType(Type);
                lutName = LutName.GetValue(item) as string; cacheName = LutCacheName.GetValue(item) as string;
                texture = LutCache.GetValue(item) as Texture2D;
                if (!ReferenceEquals(texture, null) && texture == null)
                    throw new InvalidOperationException("Shared LUT texture is destroyed.");
                textureName = texture == null ? null : texture.name;
            }
            protected BaseEntry(BaseEntry source)
            {
                Item = source.Item; Start = source.Start; Attack = source.Attack; Value = source.Value; Type = source.Type;
                lutName = source.lutName; cacheName = source.cacheName; textureName = source.textureName; texture = source.texture;
            }
            internal virtual bool IsCurrent() => Item != null && Equal(Item.t_start, Start) && Equal(Item.t_atk, Attack) &&
                Equal(Item.value, Value) && Item.type == Type &&
                string.Equals(LutName.GetValue(Item) as string, lutName, StringComparison.Ordinal) &&
                string.Equals(LutCacheName.GetValue(Item) as string, cacheName, StringComparison.Ordinal) &&
                ReferenceEquals(LutCache.GetValue(Item), texture) &&
                (ReferenceEquals(texture, null) || (texture != null && string.Equals(texture.name, textureName, StringComparison.Ordinal)));
            internal void RequireResolvedLut()
            {
                // Permitting a lazy load here would admit resource callbacks and
                // unknown replacement cache references into the expected proof.
                if (texture == null || !string.Equals(lutName, cacheName, StringComparison.Ordinal))
                    throw new InvalidOperationException("Active shared LUT needs preflight resource preparation.");
            }
        }

        private sealed class SwitchableEntry : BaseEntry
        {
            internal readonly bool DoDecay;
            internal readonly float Removing, Decay;
            private readonly string preset;
            internal SwitchableEntry(SwitchableWeatherState item) : base(item)
            { DoDecay = item.do_dec_now; Removing = item.start_removing_time; Decay = item.t_dec; preset = item.preset_name;
                RequireFinite(Removing); RequireFinite(Decay); }
            private SwitchableEntry(SwitchableEntry source, float removal) : base(source)
            { DoDecay = true; Removing = removal; Decay = source.Decay; preset = source.preset; }
            internal SwitchableEntry WithDecay(float removal) => new SwitchableEntry(this, removal);
            internal override bool IsCurrent()
            {
                var current = (SwitchableWeatherState)Item;
                return base.IsCurrent() && current.do_dec_now == DoDecay && Equal(current.start_removing_time, Removing) &&
                    Equal(current.t_dec, Decay) && string.Equals(current.preset_name, preset, StringComparison.Ordinal);
            }
        }

        private sealed class ForcedEntry : BaseEntry
        {
            internal readonly float Flat, Decay;
            internal ForcedEntry(ForcedWeatherState item) : base(item)
            { Flat = item.t_flat; Decay = item.t_dec; RequireFinite(Flat); RequireFinite(Decay); }
            internal override bool IsCurrent()
            {
                var current = (ForcedWeatherState)Item;
                return base.IsCurrent() && Equal(current.t_flat, Flat) && Equal(current.t_dec, Decay);
            }
        }

        private static void RequireType(SmartWeatherState.WeatherType type)
        {
            if ((int)type < 0 || (int)type >= WeatherSnapshotCodec.WeatherTypeCount)
                throw new InvalidOperationException("Shared weather type is invalid.");
        }
        private static void RequireFinite(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new InvalidOperationException("Shared weather evaluation is non-finite.");
        }
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }
        internal static bool Equal(float a, float b) => new FloatBits { Value = a }.Bits == new FloatBits { Value = b }.Bits;
    }
}
