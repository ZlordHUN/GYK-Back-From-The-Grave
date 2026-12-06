using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Every word the player reads about converting a legacy co-op save, in one place: the save
    /// menu's tag, the one-time question, and the plain-words reason a save was set aside. A reason
    /// never names a Steam ID, a player or a byte; it says what was found and what the player can
    /// rely on (the original files were not changed and the save still loads the old way).
    /// </summary>
    internal static class LegacyConversionWording
    {
        internal const string NeedsAttentionTag = "Needs attention";
        internal const string NeedsAttentionRowTemplate = "Needs attention: {0}";
        internal const string ConfirmQuestion = "Is this your own save?";
        internal const string ConfirmExplanation =
            "This save was made with the old co-op mode. Converting it makes a campaign you can " +
            "keep playing. Your original save is not changed.";
        internal const string ConvertLabel = "Convert it to a campaign";
        internal const string NotNowLabel = "Not now";
        internal const string ConvertedChatLine =
            "[System] Your save was converted to a campaign. Pick the new campaign from the save list.";
        internal const string ConvertedInGameChatLine =
            "[System] Your save was converted to a campaign. This game keeps playing as it is; the new campaign is in the save list.";
        internal const string ConvertFailedChatLine =
            "[System] The save could not be converted right now. It still loads the old way; try again later.";
        internal const string UnsupportedCaptureSourceChatLine =
            "[System] No supported legacy save format proves the personal and shared stat split needed for conversion. The original files are unchanged, and the save still loads the old way.";

        internal static string Confirmation => ConfirmQuestion + "\n\n" + ConfirmExplanation;

        internal static string Row(string basename) => string.Format(NeedsAttentionRowTemplate, basename);

        /// <summary>The plain-words reason the classifier set a save aside.</summary>
        internal static string Reason(LegacySlotReason reason)
        {
            switch (reason)
            {
                case LegacySlotReason.UnsupportedSlotName:
                    return "The save's name has characters the converter does not accept.";
                case LegacySlotReason.LocalSteamIdUnknown:
                    return "Steam did not say who you are, so the converter cannot tell whether this save is yours.";
                case LegacySlotReason.DownloadedCopyListedInCache:
                case LegacySlotReason.DownloadedCopyByName:
                case LegacySlotReason.DownloadedCopyByContent:
                    return "This looks like a copy downloaded from another host, not a save of your own.";
                case LegacySlotReason.CacheUnreliable:
                    return "The list of downloaded saves could not be read, so the converter cannot tell " +
                        "whether this is a copy from another host.";
                case LegacySlotReason.InfoUnreadable:
                case LegacySlotReason.InfoMalformed:
                    return "The save's description file is missing details or is damaged.";
                case LegacySlotReason.DataMissing:
                case LegacySlotReason.DataUnreadable:
                case LegacySlotReason.DataTooLarge:
                case LegacySlotReason.DataSeedUnreadable:
                    return "The save's world file could not be read as a Graveyard Keeper save.";
                case LegacySlotReason.SidecarUnreadable:
                case LegacySlotReason.SidecarMalformed:
                    return "The save's player-positions file is damaged.";
                case LegacySlotReason.SidecarSlotMismatch:
                    return "The save's player-positions file belongs to a different save.";
                case LegacySlotReason.SidecarHostAmbiguous:
                    return "The save's player-positions file does not say clearly who hosted it.";
                case LegacySlotReason.SidecarHostIsAnotherPlayer:
                    return "The save's player-positions file says someone else hosted it.";
                case LegacySlotReason.IdentityUnreadable:
                case LegacySlotReason.IdentityMalformed:
                    return "The save's player list is damaged.";
                case LegacySlotReason.IdentitySeedMismatch:
                    return "The save's player list belongs to a different world.";
                case LegacySlotReason.IdentityExcludesLocalHost:
                    return "The save's player list does not include you.";
                case LegacySlotReason.RosterTooLarge:
                    return "The save lists more players than a campaign can hold.";
                default:
                    return "The converter could not tell for certain what this save is.";
            }
        }

        /// <summary>The plain-words reason a conversion stopped on the conversion's own evidence.</summary>
        internal static string Reason(LegacyConversionReason reason)
        {
            switch (reason)
            {
                case LegacyConversionReason.ClaimUnreadable:
                case LegacyConversionReason.ClaimMismatch:
                case LegacyConversionReason.OutcomeUnreadable:
                case LegacyConversionReason.QuarantineRecordUnreadable:
                    return "The converter's own record for this save is damaged or does not match it.";
                case LegacyConversionReason.SourceChangedSinceConversion:
                    return "This save was converted earlier and has been changed since. It is not converted again.";
                case LegacyConversionReason.SourceChangedDuringConversion:
                    return "An earlier conversion of this save started and the save has changed since.";
                case LegacyConversionReason.ConvertedStoreMissing:
                case LegacyConversionReason.ConvertedSlotMissing:
                    return "This save was converted, but the campaign made from it is missing or damaged.";
                case LegacyConversionReason.StoreUnexpected:
                case LegacyConversionReason.SelectionConflict:
                    return "The campaign being made from this save holds something the converter did not put there.";
                case LegacyConversionReason.CaptureUnreadable:
                    return "The character the converter kept from this save is damaged.";
                case LegacyConversionReason.LiveHostMismatch:
                    return "The character in this save is not yours.";
                case LegacyConversionReason.LiveRecordInvalid:
                    return "Your character in this save could not be read safely.";
                case LegacyConversionReason.LiveSaveRefused:
                    return "The game refused to load this save for conversion.";
                case LegacyConversionReason.LiveSourceMismatch:
                    return "The save the game loaded is not the one being converted.";
                case LegacyConversionReason.AdmissionRefused:
                    return "The converted campaign did not pass the checks every campaign save must pass.";
                case LegacyConversionReason.CaptureSourceUnsupported:
                    return "No supported legacy save format proves the personal and shared stat split needed for conversion.";
                default:
                    return "The converter could not tell for certain what to do with this save.";
            }
        }

        /// <summary>
        /// The report file's words. Deterministic (no time), so rewriting an unchanged report
        /// changes nothing.
        /// </summary>
        internal static string Report(string basename, string reasonSentence, string code)
        {
            var text = new StringBuilder();
            text.Append("Graveyard Keeper co-op: a save needs attention\n\n");
            text.Append("Save: ").Append(basename).Append("\n\n");
            text.Append("What was found: ").Append(reasonSentence).Append("\n\n");
            text.Append("What this means: the save was not converted to a campaign. Your original save ")
                .Append("files were not changed, and the save still loads the old way.\n\n");
            text.Append("Code: ").Append(code).Append("\n\n");
            text.Append("If you fix the cause and want the converter to look again, delete this report ")
                .Append("and the matching .quarantine file, if there is one, in the folder named ")
                .Append("legacy-conversion beside the reports folder.\n");
            return text.ToString();
        }

        /// <summary>The note a player reads when they choose the "Needs attention" row.</summary>
        internal static string Note(string basename, string reasonSentence, string reportPath)
        {
            var text = new StringBuilder();
            text.Append("The save '").Append(basename).Append("' needs attention.\n\n");
            text.Append(reasonSentence).Append("\n\n");
            text.Append("Nothing was changed and the save still loads the old way.");
            if (!string.IsNullOrEmpty(reportPath))
                text.Append("\n\nA report is written to:\n").Append(reportPath);
            return text.ToString();
        }
    }
}
