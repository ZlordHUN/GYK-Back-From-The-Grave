using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The running graphs of this machine, for the stale-hold check (slice d-cov5w, fix round). A custom flow script that is still
    /// running has its flow controller and its graph; a terminated script has no graph. The graph name is the hold's identity
    /// (<see cref="EnvironmentHold"/>). The members are read by name, because the controller's fields are private to the game.
    /// If any running script's graph name cannot be read, the whole list is unknown (null), so no hold is released by mistake.
    /// This is game code: the portable tests give <see cref="EnvironmentHold.RunningGraphNames"/> a list instead.
    /// </summary>
    internal static class EnvironmentHoldLiveness
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static IEnumerable<string> RunningGraphNames()
        {
            try
            {
                var names = new List<string>();
                foreach (object script in UnityEngine.Object.FindObjectsOfType(typeof(CustomFlowScript)))
                {
                    object controller = ReadMember(script, "_fsc");
                    if (controller == null)
                        continue;
                    object graph = ReadMember(controller, "graph");
                    if (graph == null)
                        continue;
                    string name = ReadMember(graph, "name") as string;
                    if (string.IsNullOrEmpty(name))
                        return null;
                    names.Add(name);
                }
                return names;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static object ReadMember(object target, string name)
        {
            Type type = target.GetType();
            FieldInfo field = type.GetField(name, Members);
            if (field != null)
                return field.GetValue(target);
            PropertyInfo property = type.GetProperty(name, Members);
            if (property != null && property.CanRead)
                return property.GetValue(target, null);
            throw new MissingMemberException(type.FullName, name);
        }
    }
}
