using System;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Reads or installs the existing pause flag without native setters, bubble
    /// callbacks, component initialization or simulation. The guarded caller owns
    /// the target lifetime and refreshes presentation after applying its state.
    /// </summary>
    internal static class CraftNativeWorkerPause
    {
        private static readonly FieldInfo Paused = FindPausedField();

        internal static bool TryRead(CraftComponent craft, out bool paused)
        {
            paused = false;
            try
            {
                if (craft == null || Paused == null) return false;
                paused = (bool)Paused.GetValue(craft);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryWrite(CraftComponent craft, bool paused)
        {
            try
            {
                if (craft == null || Paused == null) return false;
                Paused.SetValue(craft, paused);
                return TryRead(craft, out bool actual) && actual == paused;
            }
            catch (Exception) { return false; }
        }

        private static FieldInfo FindPausedField()
        {
            for (Type type = typeof(CraftComponent); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField("_worker_is_paused",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field.FieldType == typeof(bool) && !field.IsInitOnly ? field : null;
            }
            return null;
        }
    }
}
