using System;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's handling of the environment and weather nodes after their native body has run (slice d-cov5w, notes CS and DW).
    /// Two rules apply. A store node opens a hold on this machine when it stores (<see cref="EnvironmentHold"/>), and its restore
    /// closes the hold. An environment or weather write goes to the host on the scene lane only while no hold is open: a write under
    /// a hold is the scene's temporary change and stays on this machine. Outside a live token the lane takes nothing, so such a write
    /// stays local, as it did before this slice. The host applies a sent write once, to its own state, and its weather stream then
    /// reaches every machine. The hook runs only on a guest's game, and only after a body that returned normally.
    /// </summary>
    internal static class SceneWriteEnvironmentNodes
    {
        internal const string StorePresetKind = "Flow_StoreEnvironmentPreset";
        internal const string StoreEngineKind = "Flow_StoreEnvironmentEngineState";
        internal const string WaitDayKind = "Flow_WaitDay";
        internal const string StorePresetPort = "Store preset?";
        internal const string StoreEnginePort = "Store state?";

        /// <summary>The node's own handling after its body ran. Called from the current-node wrapper, inside its context.</summary>
        internal static void AfterBody(FlowNode node)
        {
            if (node == null || !SceneWriteLive.IsGuestRun())
                return;
            string kind = node.GetType().Name;
            string owner = node.graph != null ? node.graph.name : null;
            if (kind == StorePresetKind)
            {
                ApplyStore(node, StorePresetPort, EnvironmentHold.PresetKind, owner);
                return;
            }
            if (kind == StoreEngineKind)
            {
                ApplyStore(node, StoreEnginePort, EnvironmentHold.EngineKind, owner);
                return;
            }
            // Flow_WaitDay's time-lapse is presentation: it holds the clock on this machine while it runs (note EM). Nothing is sent.
            if (kind == WaitDayKind)
            {
                EnvironmentHold.Store(EnvironmentHold.ClockKind, owner);
                return;
            }
            if (!SceneWriteEnvironmentAppliers.SendsLasting(kind, EnvironmentHold.IsWeatherHeld))
                return;
            if (!TryLiterals(node, kind, out SceneWriteLiteral[] literals))
                return;
            SceneWriteGuestLive.Write(kind, 0L, literals);
        }

        private static void ApplyStore(FlowNode node, string port, string kind, string owner)
        {
            if (!SceneWriteGuestLive.TryReadPort(node, port, out bool store))
                return;
            if (store)
                EnvironmentHold.Store(kind, owner);
            else
                EnvironmentHold.Restore(kind);
        }

        private static bool TryLiterals(FlowNode node, string kind, out SceneWriteLiteral[] literals)
        {
            literals = null;
            string[] ports = SceneWriteEnvironmentAppliers.PortsOf(kind);
            if (ports.Length == 0)
                return false;
            var written = new SceneWriteLiteral[ports.Length];
            for (int i = 0; i < ports.Length; i++)
            {
                if (!TryReadPortValue(node, ports[i], out object value) ||
                    !SceneWriteGraphReflection.TryFormatLiteral(value, out string text))
                    return false;
                written[i] = new SceneWriteLiteral(ports[i], text);
            }
            literals = written;
            return true;
        }

        private static bool TryReadPortValue(FlowNode node, string port, out object value)
        {
            value = null;
            switch (port)
            {
                case SceneWriteEnvironmentAppliers.PresetPort:
                case SceneWriteEnvironmentAppliers.TeleportTagPort:
                case SceneWriteEnvironmentAppliers.WeatherPresetPort:
                    return ReadAs<string>(node, port, out value);
                case SceneWriteEnvironmentAppliers.StatePort:
                    return ReadAs<EnvironmentEngine.State>(node, port, out value);
                case SceneWriteEnvironmentAppliers.EnableWeatherPort:
                    return ReadAs<bool>(node, port, out value);
                case SceneWriteEnvironmentAppliers.ForcedTypePort:
                    return ReadAs<SmartWeatherState.WeatherType>(node, port, out value);
                case SceneWriteEnvironmentAppliers.ForcedLutPort:
                    return ReadLutName(node, out value);
                default:
                    return ReadAs<float>(node, port, out value);
            }
        }

        /// <summary>The LUT texture's asset name. The texture data is never sent; a texture the node does not hold sends nothing.</summary>
        private static bool ReadLutName(FlowNode node, out object value)
        {
            value = null;
            if (!SceneWriteGuestLive.TryReadPort(node, SceneWriteEnvironmentAppliers.ForcedLutPort, out Texture2D texture) ||
                texture == null || string.IsNullOrEmpty(texture.name))
                return false;
            value = texture.name;
            return true;
        }

        private static bool ReadAs<T>(FlowNode node, string port, out object value)
        {
            value = null;
            if (!SceneWriteGuestLive.TryReadPort(node, port, out T typed))
                return false;
            value = typed;
            return true;
        }
    }
}
