using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Features;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Filters newly-created manual saves at the native slot-list callback.
    /// The native cache and source list remain owned by the game.
    /// </summary>
    [HarmonyPatch(typeof(PlatformSpecific), "ReadSaveSlots")]
    internal static class ManualSaveDiscoveryPatches
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void ReadSaveSlots_Prefix(
            ref PlatformSpecific.OnCompleteReadSaveSlotsDelegate on_complete)
        {
            if (on_complete == null) return;

            string capturedFolder = CaptureNativeSaveFolder();
            PlatformSpecific.OnCompleteReadSaveSlotsDelegate original = on_complete;
            on_complete = slots =>
            {
                if (slots == null)
                {
                    original(null);
                    return;
                }

                string currentFolder = CaptureNativeSaveFolder();
                List<SaveSlotData> visibleSlots =
                    CheckpointNativeMaterializationPatches.FilterDiscoveredSlots(
                        slots, capturedFolder, currentFolder);
                original(visibleSlots);
            };
        }

        private static string CaptureNativeSaveFolder()
        {
            try
            {
                string folder = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrWhiteSpace(folder)) return null;
                return Path.GetFullPath(folder);
            }
            catch
            {
                return null;
            }
        }

        private static bool SameFolder(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            string normalizedLeft = left.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string normalizedRight = right.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            if (normalizedLeft.Length == 0) normalizedLeft = Path.GetPathRoot(left);
            if (normalizedRight.Length == 0) normalizedRight = Path.GetPathRoot(right);

            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(normalizedLeft, normalizedRight, comparison);
        }
    }
}
