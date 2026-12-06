using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The story catalog's per-cutscene applier switch, as the presentation
    /// applier policy reads it. The catalog registers its reader when it
    /// initializes. Until a reader is registered, and for a script it does not
    /// know, every cutscene reads off, so a missing or failed catalog never
    /// turns an applier on.
    /// </summary>
    public static class PresentationCatalogSwitch
    {
        private static Func<string, bool> reader;

        /// <summary>Registers the catalog's reader, or null to remove it.</summary>
        public static void Register(Func<string, bool> catalogReader)
        {
            reader = catalogReader;
        }

        /// <summary>True only when a registered reader says the cutscene's switch is on.</summary>
        public static bool IsOn(string scriptName)
        {
            Func<string, bool> current = reader;
            return current != null && current(scriptName);
        }
    }
}
