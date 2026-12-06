using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Local operation evidence, never a wire payload or asset authorization.
    // Freeze bindings/configuration, not the controller value changed by weather.
    internal sealed class WeatherControllerBindings
    {
        private static readonly FieldInfo Particle = typeof(SmartControllerParameter).GetField("particle_system");
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }
        private static bool Same(float a, float b) => new FloatBits { Value = a }.Bits == new FloatBits { Value = b }.Bits;
        private readonly SmartWeatherState[] states;
        private readonly Controller[] controllers;

        internal WeatherControllerBindings(EnvironmentEngine engine)
        {
            if (!WeatherSnapshotState.NativeWeatherComponentsCurrent(engine) || Particle == null)
                throw new InvalidOperationException("Weather controller bindings are not covered.");
            states = engine.states;
            controllers = new Controller[states.Length];
            for (int i = 0; i < states.Length; i++) controllers[i] = new Controller(states[i]);
        }

        internal bool IsCurrent(EnvironmentEngine engine)
        {
            if (ReferenceEquals(engine, null) || !ReferenceEquals(engine.states, states) ||
                states.Length != controllers.Length) return false;
            for (int i = 0; i < controllers.Length; i++)
                if (!controllers[i].Matches(states[i])) return false;
            return true;
        }

        private sealed class Controller
        {
            private readonly SmartWeatherState state;
            private readonly SmartController controller;
            private readonly List<SmartControllerParameter> list;
            private readonly Parameter[] parameters;
            internal Controller(SmartWeatherState state)
            {
                this.state = state; controller = state.controller; list = controller.parameters;
                parameters = new Parameter[list.Count];
                for (int i = 0; i < list.Count; i++) parameters[i] = new Parameter(list[i]);
            }
            internal bool Matches(SmartWeatherState current)
            {
                if (!ReferenceEquals(current, state) || !ReferenceEquals(state.controller, controller) ||
                    !ReferenceEquals(controller.parameters, list) || list.Count != parameters.Length) return false;
                for (int i = 0; i < parameters.Length; i++)
                    if (!parameters[i].Matches(list[i])) return false;
                return true;
            }
        }

        private sealed class Parameter
        {
            private readonly SmartControllerParameter source;
            private readonly SmartControllerParameter.Action action;
            private readonly SmartControllerParameter.Condition condition;
            private readonly SmartControllerParameter.SubActionParticle subAction;
            private readonly object go, cmp, abs, particle, curve, gradient, material, callback;
            private readonly string property;
            private readonly float v1, v2, p1, p2, x1, x2, min, max;
            internal Parameter(SmartControllerParameter p)
            {
                source = p; action = p.action; condition = p.condition; subAction = p.action_particle;
                go = p.go; cmp = p.cmp; abs = p.abs_cmp; particle = Particle.GetValue(p);
                curve = p.p_curve; gradient = p.gradient; material = p.mat; callback = p.action_delegate;
                property = p.s; v1 = p.v1; v2 = p.v2; p1 = p.p1; p2 = p.p2;
                x1 = p.x1; x2 = p.x2; min = p.range_min; max = p.range_max;
            }
            internal bool Matches(SmartControllerParameter p) =>
                ReferenceEquals(source, p) && p.action == action && p.condition == condition &&
                p.action_particle == subAction && ReferenceEquals(p.go, go) && ReferenceEquals(p.cmp, cmp) &&
                ReferenceEquals(p.abs_cmp, abs) && ReferenceEquals(Particle.GetValue(p), particle) &&
                ReferenceEquals(p.p_curve, curve) && ReferenceEquals(p.gradient, gradient) &&
                ReferenceEquals(p.mat, material) && ReferenceEquals(p.action_delegate, callback) &&
                string.Equals(p.s, property, StringComparison.Ordinal) &&
                Same(p.v1, v1) && Same(p.v2, v2) && Same(p.p1, p1) && Same(p.p2, p2) &&
                Same(p.x1, x1) && Same(p.x2, x2) && Same(p.range_min, min) && Same(p.range_max, max);
        }
    }
}
