using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>What a co-op campaign save is to the player (user decisions 2026-12-04).</summary>
    internal enum CoopSaveKind
    {
        /// <summary>A save the player made and named, or any save older than this rule. Never written by an automatic save.</summary>
        Named,

        /// <summary>The one Auto Save: sleeping and every other automatic save update it.</summary>
        Auto,

        /// <summary>
        /// A new game that has not been saved automatically yet. Its first automatic save keeps it and
        /// makes it the Auto Save (the old Auto Save is replaced only then).
        /// </summary>
        Working
    }

    /// <summary>
    /// The kind of each co-op campaign save, kept beside the save as
    /// <c>coop_&lt;id&gt;.gyk-save-kind</c> in the native save folder. A save with no such file is
    /// a named save, so every save made before this rule stays as it was. There is one Auto Save for
    /// every game: after an automatic save, every other Auto Save and every new game that was never
    /// saved automatically is deleted (never the running game's own save, never a named save).
    /// Host only, main thread only.
    /// </summary>
    internal static class CoopSaveKinds
    {
        private const string Extension = ".gyk-save-kind";
        private const string AutoText = "auto";
        private const string WorkingText = "working";

        internal static CoopSaveKind Read(string basename)
            => Read(SaveFolder(), basename);

        internal static CoopSaveKind Read(string folder, string basename)
        {
            string path = PathOf(folder, basename);
            if (path == null) return CoopSaveKind.Named;
            try
            {
                if (!File.Exists(path)) return CoopSaveKind.Named;
                string text = File.ReadAllText(path).Trim();
                if (string.Equals(text, AutoText, StringComparison.Ordinal)) return CoopSaveKind.Auto;
                if (string.Equals(text, WorkingText, StringComparison.Ordinal)) return CoopSaveKind.Working;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CoopSaves] The kind of save '" + basename +
                    "' could not be read, so it is kept as a named save: " + ex.Message);
            }
            return CoopSaveKind.Named;
        }

        /// <summary>Marks a new game's first save, written by the new game's own bootstrap.</summary>
        internal static void MarkWorking(string folder, string basename)
        {
            if (Write(folder, basename, WorkingText))
                CoopMod.Logger.LogInfo("[CoopSaves] New game save '" + basename +
                    "' becomes the Auto Save at its first automatic save");
        }

        /// <summary>The label of an Auto Save written now.</summary>
        internal static string AutoSaveLabel()
            => "Auto Save - " + DateTime.Now.ToString("HH:mm, dd MMM yyyy");

        /// <summary>
        /// After an automatic save of the running game (<paramref name="runningBasename"/>) was saved:
        /// the save it went to (<paramref name="newCampaignId"/>'s own save, or the running game's when
        /// that id is empty) becomes the one Auto Save, and every other Auto Save and never-saved new
        /// game is deleted.
        /// </summary>
        internal static void NoteAutomaticSaveSaved(string runningBasename, Guid newCampaignId)
        {
            string folder = SaveFolder();
            string autoBasename = runningBasename;
            if (newCampaignId != Guid.Empty &&
                !CheckpointNativeMaterializationCodec.TryCreateBasename(
                    CheckpointNativeMaterializationKind.Fork, newCampaignId, out autoBasename))
                return;
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(autoBasename)) return;
            if (!Write(folder, autoBasename, AutoText)) return;
            CoopMod.Logger.LogInfo("[CoopSaves] '" + autoBasename + "' is now the Auto Save");
            RetireOtherAutoSaves(folder, autoBasename, runningBasename);
        }

        /// <summary>Removes the kind file of a save the game deleted.</summary>
        internal static void ForgetDeleted(string basename)
        {
            string path = PathOf(SaveFolder(), basename);
            if (path == null) return;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CoopSaves] The kind file of the deleted save '" + basename +
                    "' was not removed: " + ex.Message);
            }
        }

        private static void RetireOtherAutoSaves(string folder, string keep, string running)
        {
            var retired = new List<string>();
            try
            {
                foreach (string path in Directory.GetFiles(folder, "coop_*" + Extension))
                {
                    string name = Path.GetFileName(path);
                    string basename = name.Substring(0, name.Length - Extension.Length);
                    if (string.Equals(basename, keep, StringComparison.Ordinal) ||
                        string.Equals(basename, running, StringComparison.Ordinal))
                        continue;
                    retired.Add(basename);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CoopSaves] The older Auto Save could not be looked for: " +
                    ex.Message);
                return;
            }
            foreach (string basename in retired)
                DeleteSave(folder, basename);
        }

        /// <summary>
        /// Whether a save may be deleted as an older automatic save: it is marked as the Auto Save or
        /// as a new game never saved automatically, and it is not the loaded game. A named save never is.
        /// </summary>
        private static bool IsUnusedAutomaticSave(string folder, string basename)
        {
            if (string.Equals(basename, MainGame.me?.save_slot?.filename_no_extension,
                    StringComparison.Ordinal))
                return false;
            CoopSaveKind kind = Read(folder, basename);
            return kind == CoopSaveKind.Auto || kind == CoopSaveKind.Working;
        }

        private static void DeleteSave(string folder, string basename)
        {
            if (!IsUnusedAutomaticSave(folder, basename)) return;
            bool hasFiles;
            try
            {
                hasFiles = File.Exists(Path.Combine(folder, basename + ".dat")) ||
                    File.Exists(Path.Combine(folder, basename + ".info"));
            }
            catch (Exception) { hasFiles = true; }
            if (!hasFiles)
            {
                ForgetDeleted(basename);
                return;
            }
            try
            {
                // The game's own delete: the in-use rules are asked again, and the typed save's index
                // entry is retired with the files.
                PlatformSpecific.DeleteSlot(new SaveSlotData { filename_no_extension = basename }, () =>
                {
                    try
                    {
                        GraveyardKeeperCoop.Multiplayer.MultiplayerSavePositions.DeleteSidecar(basename);
                        GraveyardKeeperCoop.Multiplayer.PlayerIdentificationColorSync
                            .DeleteCampaignRecord(basename);
                    }
                    finally { ForgetDeleted(basename); }
                    CoopMod.Logger.LogInfo("[CoopSaves] Deleted the older Auto Save '" + basename + "'");
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CoopSaves] The older Auto Save '" + basename +
                    "' was not deleted: " + ex.Message);
            }
        }

        private static bool Write(string folder, string basename, string text)
        {
            string path = PathOf(folder, basename);
            if (path == null) return false;
            string stage = path + ".new";
            try
            {
                File.WriteAllText(stage, text);
                if (File.Exists(path)) File.Delete(path);
                File.Move(stage, path);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CoopSaves] The kind of save '" + basename +
                    "' was not written: " + ex.Message);
                try { if (File.Exists(stage)) File.Delete(stage); }
                catch (Exception) { }
                return false;
            }
        }

        private static string PathOf(string folder, string basename)
        {
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(basename) ||
                !basename.StartsWith("coop_", StringComparison.Ordinal) ||
                basename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
            return Path.Combine(folder, basename + Extension);
        }

        private static string SaveFolder()
        {
            try { return PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { return null; }
        }
    }
}
