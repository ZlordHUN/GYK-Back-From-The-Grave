using System;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Refuses a native slot-writer entry that has no usable filename. The
    /// outer native SaveGame callback is the only completion authority for an
    /// untracked delayed write, so refusal completes that exact callback once.
    /// </summary>
    internal static class ManualSaveNativeFilenameGuard
    {
        internal static bool TryFindEmptyFilename(object[] args,
            out SaveSlotData slot, out string error)
        {
            slot = null;
            error = null;
            if (args == null) return false;
            for (int index = 0; index < args.Length; index++)
            {
                if (!(args[index] is SaveSlotData candidate)) continue;
                slot = candidate;
                if (!string.IsNullOrWhiteSpace(candidate.filename_no_extension))
                {
                    slot = null;
                    return false;
                }

                error = "the native save writer has no filename";
                return true;
            }
            return false;
        }

        internal static void CompleteFailure(object[] args)
            => CompleteFailure(args,
                "[ManualSave] Refused native save writer with an empty filename");

        internal static void CompleteFailure(object[] args, string message)
        {
            CoopMod.Logger.LogWarning(message);
            if (args == null) return;
            for (int index = 0; index < args.Length; index++)
            {
                if (!(args[index] is PlatformSpecific.OnSaveCompleteDelegate completion))
                    continue;
                try { completion(null); }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] Native save refusal callback threw: " +
                        exception.GetType().Name);
                }
                return;
            }
        }
    }
}
