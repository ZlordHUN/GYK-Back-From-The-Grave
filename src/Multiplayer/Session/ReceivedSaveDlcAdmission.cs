using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable admission snapshot for the native OnLoadSlot DLC checks.
    /// Availability queries may invoke Unity logging callbacks, so the detached
    /// decoded save and its phrase list must still match this snapshot afterward.
    /// </summary>
    internal sealed class ReceivedSaveDlcAdmission
    {
        private const string StoriesPhrase = "@cognac_about_1";
        private const string RefugeesPhrase = "@zone_refugees_camp_tp";
        private const string SoulsPhrase = "@souls_s_s4_ask_1";

        private readonly GameSave save;
        private readonly List<string> phrases;
        private readonly string[] phraseSnapshot;
        private readonly bool needsStories;
        private readonly bool needsRefugees;
        private readonly bool needsSouls;

        private ReceivedSaveDlcAdmission(GameSave save, List<string> phrases,
            string[] phraseSnapshot, bool needsStories, bool needsRefugees,
            bool needsSouls)
        {
            this.save = save;
            this.phrases = phrases;
            this.phraseSnapshot = phraseSnapshot;
            this.needsStories = needsStories;
            this.needsRefugees = needsRefugees;
            this.needsSouls = needsSouls;
        }

        internal int RequirementCount =>
            (needsStories ? 1 : 0) + (needsRefugees ? 1 : 0) + (needsSouls ? 1 : 0);

        internal static string PackName(DLCEngine.DLCVersion requirement)
        {
            switch (requirement)
            {
                case DLCEngine.DLCVersion.Stories: return "Stranger Sins";
                case DLCEngine.DLCVersion.Refugees: return "Game of Crone";
                case DLCEngine.DLCVersion.Souls: return "Better Save Soul";
                default: return requirement.ToString();
            }
        }

        /// <summary>Returns required native DLCs in OnLoadSlot's exact check order.</summary>
        internal DLCEngine.DLCVersion RequirementAt(int index)
        {
            if (needsStories)
            {
                if (index == 0) return DLCEngine.DLCVersion.Stories;
                index--;
            }
            if (needsRefugees)
            {
                if (index == 0) return DLCEngine.DLCVersion.Refugees;
                index--;
            }
            if (needsSouls && index == 0)
                return DLCEngine.DLCVersion.Souls;
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        internal static bool TryCapture(GameSave decoded,
            out ReceivedSaveDlcAdmission admission)
        {
            admission = null;
            if (decoded == null || decoded.unlocked_phrases == null)
                return false;

            List<string> phrases = decoded.unlocked_phrases;
            var snapshot = new string[phrases.Count];
            bool stories = false;
            bool refugees = false;
            bool souls = false;
            for (int i = 0; i < phrases.Count; i++)
            {
                string phrase = phrases[i];
                snapshot[i] = phrase;
                if (string.Equals(phrase, StoriesPhrase, StringComparison.Ordinal))
                    stories = true;
                else if (string.Equals(phrase, RefugeesPhrase, StringComparison.Ordinal))
                    refugees = true;
                else if (string.Equals(phrase, SoulsPhrase, StringComparison.Ordinal))
                    souls = true;
            }

            admission = new ReceivedSaveDlcAdmission(decoded, phrases, snapshot,
                stories, refugees, souls);
            return true;
        }

        /// <summary>
        /// Checks both the decoded object/list identities and every list entry.
        /// This also detects callback changes to unrelated phrases, preserving
        /// the complete detached list passed on to native completion.
        /// </summary>
        internal bool IsUnchanged(GameSave decoded)
        {
            if (!ReferenceEquals(decoded, save) ||
                !ReferenceEquals(decoded.unlocked_phrases, phrases) ||
                phrases.Count != phraseSnapshot.Length)
                return false;

            for (int i = 0; i < phraseSnapshot.Length; i++)
            {
                if (!string.Equals(phrases[i], phraseSnapshot[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// The live-play form of <see cref="IsUnchanged"/>, for a received world
        /// that has been promoted into play. Normal play unlocks phrases
        /// (GameSave.UnlockPhrase appends to the list) and the host's
        /// technology snapshot replaces the whole list, so neither the list's
        /// identity nor its exact contents can stay pinned. The joined world's
        /// DLC set still holds while the save is the admitted object and every
        /// DLC marker it was admitted with is still unlocked.
        /// </summary>
        internal bool IsDlcSetHeldDuringPlay(GameSave decoded)
        {
            if (!ReferenceEquals(decoded, save))
                return false;

            List<string> current = decoded.unlocked_phrases;
            if (current == null)
                return false;
            if (needsStories && !current.Contains(StoriesPhrase))
                return false;
            if (needsRefugees && !current.Contains(RefugeesPhrase))
                return false;
            if (needsSouls && !current.Contains(SoulsPhrase))
                return false;
            return true;
        }
    }
}
