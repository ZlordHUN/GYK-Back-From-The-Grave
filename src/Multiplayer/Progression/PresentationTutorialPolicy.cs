namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The closed, reviewed table of the tutorial ids a
    /// <see cref="PresentationCommandKind.Tutorial"/> command can name, and the
    /// 16-bit code it carries for each.
    ///
    /// The game opens a tutorial window by a string: <c>Flow_TutorialWindow</c>
    /// passes its "id" input to <c>TutorialGUI.Open</c>, which shows the child
    /// of the window with that name and marks the local character taught
    /// (<c>tut_shown_</c> plus the id). The command carries a code, and a
    /// sender refuses to send a tutorial whose id is not in this table.
    ///
    /// The ids are the ones the game's tutorial nodes really use. The survey of
    /// 2026-11-03 read the "id" input of all 16 <c>Flow_TutorialWindow</c> nodes
    /// in the 11 graph assets that hold the node (the story graph manifest
    /// counts them): 15 name one of the ten ids below as a literal, and the 16th,
    /// in the <c>test_new_blocks</c> test graph, has no id at all. The game's
    /// other callers of <c>TutorialGUI.Open</c> are the pause menu's controls
    /// help and tutorial list and the build desk's first use; the node's
    /// ids are what a presentation shows, and the menu's are not, so they are
    /// not in the table.
    ///
    /// The numbers are a wire contract once a build sends them. A new id takes
    /// the next free number; a number is never reused or changed.
    ///
    /// The table is exact and ordinal: the game compares the id with the name of
    /// the window's child exactly, so a different case, a space or a prefix is
    /// another id and is refused. This class is pure so a sender can refuse an id
    /// before building a frame, and a suite can check the whole table without
    /// the game's types.
    /// </summary>
    public static class PresentationTutorialPolicy
    {
        /// <summary>The number of ids in the table, which is also the largest code.</summary>
        public const int KnownTutorialCount = 10;

        /// <summary>
        /// The code of one tutorial id. False, with zero, for an id outside the
        /// table, an empty or missing id, and any other spelling of a listed one.
        /// </summary>
        public static bool TryFromNative(string tutorialId, out ushort code)
        {
            switch (tutorialId)
            {
                case "tut_1":
                    code = 1;
                    return true;
                case "tut_build":
                    code = 2;
                    return true;
                case "tut_energy":
                    code = 3;
                    return true;
                case "tut_grave":
                    code = 4;
                    return true;
                case "tut_hud_right":
                    code = 5;
                    return true;
                case "tut_npc_list":
                    code = 6;
                    return true;
                case "tut_pickup":
                    code = 7;
                    return true;
                case "tut_refugees":
                    code = 8;
                    return true;
                case "tut_souls":
                    code = 9;
                    return true;
                case "tut_tech":
                    code = 10;
                    return true;
                default:
                    code = 0;
                    return false;
            }
        }

        /// <summary>
        /// The game's id of one code. False, with null, for zero and any code
        /// above the table.
        /// </summary>
        public static bool TryToNative(ushort code, out string tutorialId)
        {
            switch (code)
            {
                case 1:
                    tutorialId = "tut_1";
                    return true;
                case 2:
                    tutorialId = "tut_build";
                    return true;
                case 3:
                    tutorialId = "tut_energy";
                    return true;
                case 4:
                    tutorialId = "tut_grave";
                    return true;
                case 5:
                    tutorialId = "tut_hud_right";
                    return true;
                case 6:
                    tutorialId = "tut_npc_list";
                    return true;
                case 7:
                    tutorialId = "tut_pickup";
                    return true;
                case 8:
                    tutorialId = "tut_refugees";
                    return true;
                case 9:
                    tutorialId = "tut_souls";
                    return true;
                case 10:
                    tutorialId = "tut_tech";
                    return true;
                default:
                    tutorialId = null;
                    return false;
            }
        }
    }
}
