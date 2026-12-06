using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The closed list of things a cutscene may ask another machine to SHOW.
    ///
    /// The list exists so that an observer never has to re-run the script that
    /// produced a presentation: a script run mutates quests, inventories and
    /// flags, a command from this list can only change what is on screen and in
    /// the speakers, and a participant's own character while the presentation
    /// holds it, which the player-pose restore puts back. A kind that is not
    /// listed here cannot be expressed, so it cannot be sent, decoded or
    /// applied.
    ///
    /// Values are grouped with gaps (session 1.., camera 10.., screen 20.., UI
    /// 30.., audio 40.., effects 50.., actors 60.., environment 70..) so a
    /// later kind joins its group without renumbering the others. The numbers
    /// are a wire contract since protocol revision 59, whose frames carry them:
    /// a new kind takes a free number, and changing one takes a revision.
    /// </summary>
    public enum PresentationCommandKind : byte
    {
        /// <summary>The unset value. Never defined, never encoded, never decoded.</summary>
        None = 0,

        /// <summary>Opens a presentation: the script name and where it started.</summary>
        SessionBegin = 1,
        /// <summary>Closes a presentation. Nothing may follow it under the same id.</summary>
        SessionEnd = 2,
        /// <summary>Returns every durable slot to its default while the presentation stays open.</summary>
        Cleanup = 3,

        Letterbox = 10,
        CameraFlyTo = 11,
        CameraFlyBack = 12,
        /// <summary>Flies the camera to a world object, a member's avatar or a scene object.</summary>
        CameraCinematicFly = 13,
        /// <summary>Eases to a target, holds it and ends by itself.</summary>
        CameraCinematics = 14,
        /// <summary>Shakes the camera with one of the game's presets.</summary>
        CameraShake = 15,

        Fade = 20,
        FilterSet = 21,

        IllustrationShow = 30,
        /// <summary>
        /// Opens the illustration panel, with or without its dark background,
        /// or closes it. The panel carries no text: its one label is the
        /// Subtitle slot's, whichever node set it. The game's open and close
        /// both clear the label and the illustration, so a sender emits
        /// <see cref="SubtitleHide"/> and a hidden <see cref="IllustrationShow"/>
        /// beside each panel command, and all three only when the game's open
        /// or close ran: a node asked to open an open panel, or to close a
        /// closed one, only logs an error. A summary lists the illustration
        /// before the panel, so an applier applies a restored panel before the
        /// illustration and subtitle slots, or applies those again after
        /// opening it.
        /// </summary>
        IllustrationPanel = 31,
        SubtitleShow = 32,
        SubtitleHide = 33,
        PerspectiveText = 34,
        /// <summary>A line in the corner: a voice, a speaker sprite and the text.</summary>
        CornerTalk = 35,
        CornerTalkHide = 36,
        Tutorial = 37,
        HudVisibility = 38,
        /// <summary>Plays the game's intro, with or without its words.</summary>
        IntroPlay = 39,

        AudioCue = 40,
        /// <summary>Stops every instance of a sound, at once or fading out.</summary>
        AudioStop = 41,
        /// <summary>Pushes an override track, removes one, or removes all this presentation added.</summary>
        MusicOverride = 42,
        MusicPlay = 43,
        AudioMixer = 44,
        /// <summary>Pauses or unpauses one playlist by name.</summary>
        PlaylistPause = 45,
        /// <summary>Plays a clip on the ambient playlist, or stops it with no clip.</summary>
        AmbientPlay = 46,
        /// <summary>Fades one sound group to a volume.</summary>
        AudioGroupVolume = 47,
        /// <summary>Transitions the mixer to a named snapshot.</summary>
        AudioSnapshot = 48,

        EffectOneShot = 50,
        /// <summary>A floating text bubble at a world position or over a member's avatar.</summary>
        EffectBubble = 51,

        ActorWalkTo = 60,
        ActorFacing = 61,
        ActorAnimation = 62,
        ActorCarry = 63,
        ActorFinalPose = 64,
        FormationAssign = 65,
        /// <summary>Sets one animator parameter of a world object or a member's avatar.</summary>
        ActorAnimatorParam = 66,

        /// <summary>Holds the environment engine's state, or releases it.</summary>
        EnvironmentState = 70,
        /// <summary>Holds an environment preset, or releases it.</summary>
        EnvironmentPreset = 71,
        /// <summary>Holds a time of day on screen, or releases it.</summary>
        PseudoTime = 72,
        /// <summary>Holds forced rain, wind and fog, or releases them.</summary>
        WeatherOverride = 73
    }

    /// <summary>
    /// The screen filters a <see cref="PresentationCommandKind.FilterSet"/> may
    /// switch. A closed list instead of a name, so a peer cannot ask for an
    /// arbitrary post-processing component by string.
    /// </summary>
    public enum PresentationFilterKind : byte
    {
        None = 0,
        TvWideScreen = 1,
        VcrGlitch = 2,
        SceneInThePast = 3
    }

    /// <summary>
    /// The direction of a <see cref="PresentationCommandKind.Fade"/>, named by
    /// what it leaves on screen. The game names its fades the other way round:
    /// <c>Flow_CameraFade</c> with <c>FadeType.In</c> calls
    /// <c>CameraTools.Fade</c>, which covers the screen, and with
    /// <c>FadeType.Out</c> calls <c>CameraTools.UnFade</c>, which reveals it.
    /// So a sender maps them like this:
    /// <list type="bullet">
    /// <item><c>FadeType.In</c> is <see cref="Cover"/>.</item>
    /// <item><c>FadeType.Out</c> is <see cref="Reveal"/>.</item>
    /// <item>An "immediate" <c>InOut</c>, which covers in no time and reveals
    /// in its time, is <see cref="Cover"/> with a zero duration followed by
    /// <see cref="Reveal"/> with that time.</item>
    /// <item>An <c>InOut</c> that is not immediate covers in its time and then
    /// reveals in the same time, so it is <see cref="CoverThenReveal"/> with
    /// that time.</item>
    /// </list>
    /// The game passes 0 s for an immediate <c>In</c> or <c>Out</c> as well.
    /// </summary>
    public enum PresentationFadeMode : byte
    {
        None = 0,
        /// <summary>From the fade colour to the scene: the screen ends clear.</summary>
        Reveal = 1,
        /// <summary>From the scene to the fade colour: the screen ends covered.</summary>
        Cover = 2,
        /// <summary>
        /// Covered and revealed again inside one command: the screen ends clear.
        /// The duration is the length of each half, so the whole takes twice
        /// as long.
        /// </summary>
        CoverThenReveal = 3
    }

    /// <summary>
    /// The state an <see cref="PresentationCommandKind.EnvironmentState"/>
    /// holds. The game's <c>EnvironmentEngine.State</c> is <c>RealTime = 0</c>
    /// and <c>Inside = 1</c>; the list moves both up by one and puts
    /// <see cref="Released"/> first, so zero stays the refused value.
    /// </summary>
    public enum PresentationEnvironmentState : byte
    {
        None = 0,
        /// <summary>Follow this machine's own world state. The slot's default.</summary>
        Released = 1,
        RealTime = 2,
        Inside = 3
    }

    /// <summary>
    /// How an <see cref="PresentationCommandKind.IntroPlay"/> plays the intro:
    /// the game's <c>Flow_ShowIntro</c> "no words" input false or true.
    /// </summary>
    public enum PresentationIntroMode : byte
    {
        None = 0,
        Words = 1,
        NoWords = 2
    }

    /// <summary>
    /// The parameter type of an
    /// <see cref="PresentationCommandKind.ActorAnimatorParam"/>: the game's
    /// <c>AnimatorStateOverriderAtom.AnimatorStates</c> <c>FLOAT</c>,
    /// <c>INT</c> and <c>BOOL</c>, each moved up by one.
    /// </summary>
    public enum PresentationAnimatorParamType : byte
    {
        None = 0,
        Float = 1,
        Int = 2,
        Bool = 3
    }

    /// <summary>
    /// The colour of an <see cref="PresentationCommandKind.EffectBubble"/>:
    /// the game's <c>EffectBubblesManager.BubbleColor</c>, which runs from
    /// <c>White = -1</c> to <c>Relation = 4</c>, moved up by two.
    /// </summary>
    public enum PresentationBubbleColor : byte
    {
        None = 0,
        White = 1,
        Red = 2,
        Green = 3,
        Energy = 4,
        Sanity = 5,
        Relation = 6
    }

    /// <summary>
    /// The state an <see cref="PresentationCommandKind.IllustrationPanel"/>
    /// leaves the game's illustration panel in. <c>IllustrationsGUI.Open</c>
    /// fades its dark background in only when it is asked to, and
    /// <c>Hide</c> fades it out. <c>FlowFlow_IllustrationsGUI_Vendor</c>
    /// opens with the background and <c>Flow_ShowSubtitle</c> without it.
    /// </summary>
    public enum PresentationPanelState : byte
    {
        None = 0,
        /// <summary>Hidden, the background faded out. The slot's default.</summary>
        Closed = 1,
        /// <summary>Open on the dark background.</summary>
        OpenDark = 2,
        /// <summary>Open with the scene still visible behind it.</summary>
        OpenClear = 3
    }

    /// <summary>
    /// The voice of a <see cref="PresentationCommandKind.CornerTalk"/>: the
    /// game's <c>SmartSpeechEngine.VoiceID</c> moved up by one, so that zero
    /// stays the refused value. <see cref="Silent"/> is <c>VoiceID.None</c>,
    /// <c>Skull</c> to <c>EuricInBag</c> follow the game's order, and
    /// <see cref="Player"/> is <c>VoiceID.Player</c> (100). The game's
    /// <c>Unused</c> to <c>Unused5</c> (101 to 105) are not listed.
    /// </summary>
    public enum PresentationVoice : byte
    {
        None = 0,
        /// <summary>
        /// The game's <c>VoiceID.None</c>: no blabber, by inference. The game
        /// plays the voice its data lists for None, if it lists one.
        /// </summary>
        Silent = 1,
        Skull = 2,
        Bishop = 3,
        Inquisitor = 4,
        Actress = 5,
        Merchant = 6,
        Cultist = 7,
        Astrologer = 8,
        Guard = 9,
        Donkey = 10,
        CellPhone = 11,
        TavernKeeper = 12,
        Blacksmith = 13,
        Actor = 14,
        RedEye = 15,
        Dig = 16,
        Carpenter = 17,
        FarmersSon = 18,
        FarmersDaughter = 19,
        Engineer = 20,
        Capitan = 21,
        Witch = 22,
        LightKeeper = 23,
        Miller = 24,
        Farmer = 25,
        WoodCutter = 26,
        Ghost = 27,
        Zombie = 28,
        LordCommander = 29,
        Satyr = 30,
        Gypsy = 31,
        MsChain = 32,
        Gunter = 33,
        Bella = 34,
        Jove = 35,
        Lucius = 36,
        Teacher = 37,
        WitchYoung = 38,
        MasterAlarich = 39,
        Beatris = 40,
        MarquisTeodoroJr = 41,
        Hunchback = 42,
        GhostPriest = 43,
        WomanBlackGold = 44,
        Shepherd = 45,
        VampireCommon = 46,
        RefugeeCoffinMaker = 47,
        RefugeeCook = 48,
        RefugeeTanner = 49,
        MarquisTeodoroJrAfflicted = 50,
        RefugeeMoneylender = 51,
        RefugeeMan = 52,
        ShepherdsWife = 53,
        VampireCarl = 54,
        Potter = 55,
        BeeKeeper = 56,
        Euric = 57,
        Smiler = 58,
        EuricInBag = 59,
        Player = 101
    }

    /// <summary>
    /// What a command leaves behind once it has been shown. This is what decides
    /// whether a peer that arrives later has to be told about it, and whether an
    /// abnormal end owes a restore.
    /// </summary>
    public enum PresentationPersistence : byte
    {
        /// <summary>Refused: the kind is not defined.</summary>
        None = 0,
        /// <summary>Overwrites the single value of its slot; only the latest matters.</summary>
        ReplaceSlot = 1,
        /// <summary>
        /// Adds or removes one keyed member of its slot's set. The stop-all
        /// form of a music override empties the set.
        /// </summary>
        KeyedSet = 2,
        /// <summary>Momentary: nothing remains after it has played.</summary>
        OneShot = 3,
        /// <summary>Ends the presentation; no later command of that presentation is valid.</summary>
        Terminal = 4
    }

    /// <summary>
    /// Who is meant to apply a command. Declared per kind so that a command that
    /// touches one character's personal state cannot be projected onto others.
    /// </summary>
    public enum PresentationAudience : byte
    {
        /// <summary>Refused: the kind is not defined.</summary>
        None = 0,
        /// <summary>Every peer that is shown the presentation.</summary>
        AllObservers = 1,
        /// <summary>Only peers whose character the presentation holds.</summary>
        Participants = 2,
        /// <summary>
        /// Only the peer that runs the script. A kind with this audience stays
        /// in the vocabulary so that peer's own checkpoint and cleanup see it,
        /// but it is not for others. No kind answers it now: since the user's
        /// decision of 2026-11-03 the tutorial window is for participants.
        /// </summary>
        InitiatorOnly = 3
    }

    /// <summary>
    /// How a value this kind left behind is brought to a peer that starts
    /// watching after it was shown. A slot that is back at its default is never
    /// replayed, whatever its kind says.
    /// </summary>
    public enum PresentationLateJoinRule : byte
    {
        /// <summary>Refused: the kind is not defined.</summary>
        None = 0,
        /// <summary>Send the retained value as it was.</summary>
        Replay = 1,
        /// <summary>Send the retained value with a zero duration: the end state, not the transition.</summary>
        ReplayInstant = 2,
        /// <summary>
        /// Send nothing: the kind is momentary, ends the presentation, returns a
        /// slot to the default a late peer already has, or is not for others.
        /// </summary>
        Skip = 3
    }

    /// <summary>
    /// The durable state a command writes. A checkpoint keeps one value (or one
    /// bounded set) per slot, and a cleanup owes one restore per slot, so the
    /// slot list is what both are exhaustive over.
    /// </summary>
    public enum PresentationSlot : byte
    {
        /// <summary>No durable state: the kind is momentary, terminal or undefined.</summary>
        None = 0,
        Session = 1,
        Letterbox = 2,
        Camera = 3,
        // Number 4 was the CameraCinematics slot until the fourth
        // presentation slice retired it: a cinematic ends by itself, so its
        // kind is a one-shot. The number stays unused, and no kind writes it.
        Fade = 5,
        Filters = 6,
        Illustration = 7,
        IllustrationPanel = 8,
        Subtitle = 9,
        PerspectiveText = 10,
        CornerTalk = 11,
        Tutorial = 12,
        Hud = 13,
        LoopingSounds = 14,
        MusicOverrides = 15,
        Mixer = 16,
        ActorCarry = 17,
        ActorFinalPose = 18,
        Formation = 19,
        EnvironmentState = 20,
        EnvironmentPreset = 21,
        PseudoTime = 22,
        Weather = 23,
        Ambient = 24,
        MixerSnapshot = 25,
        Playlists = 26,
        GroupVolumes = 27,
        ActorAnimatorParams = 28
    }

    /// <summary>
    /// The parts a command body is made of. Each kind names the parts it
    /// carries; a part a kind does not name is neither stored nor encoded, so
    /// there is no spare field a peer could smuggle a value through.
    /// </summary>
    [Flags]
    public enum PresentationCommandFields : ushort
    {
        None = 0,
        /// <summary>
        /// One byte from the kind's closed list: a fade mode, a filter, an
        /// intro mode, a bubble colour, an animator parameter type, an
        /// environment state, a panel state or a voice.
        /// </summary>
        Mode = 1,
        /// <summary>One boolean; its meaning belongs to the kind.</summary>
        Flag = 2,
        /// <summary>A sixteen-bit code from a list owned elsewhere; never zero.</summary>
        Id = 4,
        /// <summary>Seconds, 0..120.</summary>
        Duration = 8,
        /// <summary>Red, green, blue, alpha.</summary>
        Color = 16,
        /// <summary>Three finite floats.</summary>
        Vector = 32,
        /// <summary>A world object: unique id, object id and custom tag.</summary>
        Actor = 64,
        /// <summary>A short identifier.</summary>
        Name = 128,
        /// <summary>Text shown to the player.</summary>
        Text = 256,
        /// <summary>One to four ordered, distinct member ids.</summary>
        Roster = 512,
        /// <summary>One finite float whose range belongs to the kind.</summary>
        Value = 1024,
        /// <summary>
        /// One session member id: the authenticated Steam id the session uses
        /// for a member, never zero where it names one. It names that
        /// member's player avatar, which has no unique id a world object
        /// could be named by. A kind that carries the part reads zero when
        /// its target is not a member.
        ///
        /// What a command that names a member may change is the applier's
        /// rule, and nothing in the vocabulary enforces it. Every machine
        /// applies such a command only when the member is a participant, one
        /// of the peers whose character the presentation holds, as
        /// <see cref="PresentationAudience.Participants"/> names them, or
        /// when the target is the presentation-only stand-in a formation
        /// placed. Otherwise every machine ignores it, so all machines agree.
        /// Within that:
        /// <list type="bullet">
        /// <item>The kinds that owe the player-pose restore, the six actor
        /// kinds and, as a precaution, the timed cinematic, change the
        /// member's own character on the member's own machine only while the
        /// presentation holds that member's control. On every other machine
        /// they drive its representation of the avatar.</item>
        /// <item>The camera flights and the bubble only follow or mark an
        /// avatar, so they apply wherever the member is a participant, and
        /// move no one.</item>
        /// <item>It never touches the member's inventory, parameters, buffs
        /// or save state. <c>PresentationCleanupObligation.PlayerPose</c>
        /// restores the position, facing, animation and control.</item>
        /// </list>
        /// An applier that follows this rule keeps one player's presentation
        /// from overwriting another player's personal state; until one
        /// exists, nothing does. The vocabulary cannot check membership or
        /// participation: a receiver must refuse a member id that is not in
        /// its session.
        /// </summary>
        Member = 2048
    }

    /// <summary>
    /// The classification of every command kind. Each question is one
    /// exhaustive switch whose default is the refused value, so a kind added to
    /// the enum answers "refused" to all of them until someone decides each
    /// answer; nothing is inferred from a neighbouring kind or from the group a
    /// number falls in.
    ///
    /// The table is a declaration. It becomes enforcement only where a sender, a
    /// receiver, a checkpoint or a cleanup consults it.
    /// </summary>
    public static class PresentationCommandPolicy
    {
        /// <summary>The number of defined kinds; a test counts the switches against it.</summary>
        public const int DefinedKindCount = 43;

        /// <summary>
        /// True only for a listed kind. Written as its own switch, not derived
        /// from another table, so the two can be checked against each other.
        /// </summary>
        public static bool IsDefined(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.SessionEnd:
                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.Fade:
                case PresentationCommandKind.FilterSet:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                case PresentationCommandKind.Tutorial:
                case PresentationCommandKind.HudVisibility:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.AudioSnapshot:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                case PresentationCommandKind.ActorCarry:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.FormationAssign:
                case PresentationCommandKind.ActorAnimatorParam:
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedFilter(PresentationFilterKind filter)
        {
            switch (filter)
            {
                case PresentationFilterKind.TvWideScreen:
                case PresentationFilterKind.VcrGlitch:
                case PresentationFilterKind.SceneInThePast:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedFadeMode(PresentationFadeMode mode)
        {
            switch (mode)
            {
                case PresentationFadeMode.Reveal:
                case PresentationFadeMode.Cover:
                case PresentationFadeMode.CoverThenReveal:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedEnvironmentState(PresentationEnvironmentState state)
        {
            switch (state)
            {
                case PresentationEnvironmentState.Released:
                case PresentationEnvironmentState.RealTime:
                case PresentationEnvironmentState.Inside:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedIntroMode(PresentationIntroMode mode)
        {
            switch (mode)
            {
                case PresentationIntroMode.Words:
                case PresentationIntroMode.NoWords:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedAnimatorParamType(PresentationAnimatorParamType type)
        {
            switch (type)
            {
                case PresentationAnimatorParamType.Float:
                case PresentationAnimatorParamType.Int:
                case PresentationAnimatorParamType.Bool:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedBubbleColor(PresentationBubbleColor color)
        {
            switch (color)
            {
                case PresentationBubbleColor.White:
                case PresentationBubbleColor.Red:
                case PresentationBubbleColor.Green:
                case PresentationBubbleColor.Energy:
                case PresentationBubbleColor.Sanity:
                case PresentationBubbleColor.Relation:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefinedPanelState(PresentationPanelState state)
        {
            switch (state)
            {
                case PresentationPanelState.Closed:
                case PresentationPanelState.OpenDark:
                case PresentationPanelState.OpenClear:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True for a listed voice: 1 to 59 and 101. The gap is the game's:
        /// its voice ids jump from <c>EuricInBag</c> (58) to <c>Player</c> (100).
        /// </summary>
        public static bool IsDefinedVoice(PresentationVoice voice)
        {
            switch (voice)
            {
                case PresentationVoice.Silent:
                case PresentationVoice.Skull:
                case PresentationVoice.Bishop:
                case PresentationVoice.Inquisitor:
                case PresentationVoice.Actress:
                case PresentationVoice.Merchant:
                case PresentationVoice.Cultist:
                case PresentationVoice.Astrologer:
                case PresentationVoice.Guard:
                case PresentationVoice.Donkey:
                case PresentationVoice.CellPhone:
                case PresentationVoice.TavernKeeper:
                case PresentationVoice.Blacksmith:
                case PresentationVoice.Actor:
                case PresentationVoice.RedEye:
                case PresentationVoice.Dig:
                case PresentationVoice.Carpenter:
                case PresentationVoice.FarmersSon:
                case PresentationVoice.FarmersDaughter:
                case PresentationVoice.Engineer:
                case PresentationVoice.Capitan:
                case PresentationVoice.Witch:
                case PresentationVoice.LightKeeper:
                case PresentationVoice.Miller:
                case PresentationVoice.Farmer:
                case PresentationVoice.WoodCutter:
                case PresentationVoice.Ghost:
                case PresentationVoice.Zombie:
                case PresentationVoice.LordCommander:
                case PresentationVoice.Satyr:
                case PresentationVoice.Gypsy:
                case PresentationVoice.MsChain:
                case PresentationVoice.Gunter:
                case PresentationVoice.Bella:
                case PresentationVoice.Jove:
                case PresentationVoice.Lucius:
                case PresentationVoice.Teacher:
                case PresentationVoice.WitchYoung:
                case PresentationVoice.MasterAlarich:
                case PresentationVoice.Beatris:
                case PresentationVoice.MarquisTeodoroJr:
                case PresentationVoice.Hunchback:
                case PresentationVoice.GhostPriest:
                case PresentationVoice.WomanBlackGold:
                case PresentationVoice.Shepherd:
                case PresentationVoice.VampireCommon:
                case PresentationVoice.RefugeeCoffinMaker:
                case PresentationVoice.RefugeeCook:
                case PresentationVoice.RefugeeTanner:
                case PresentationVoice.MarquisTeodoroJrAfflicted:
                case PresentationVoice.RefugeeMoneylender:
                case PresentationVoice.RefugeeMan:
                case PresentationVoice.ShepherdsWife:
                case PresentationVoice.VampireCarl:
                case PresentationVoice.Potter:
                case PresentationVoice.BeeKeeper:
                case PresentationVoice.Euric:
                case PresentationVoice.Smiler:
                case PresentationVoice.EuricInBag:
                case PresentationVoice.Player:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// What the kind leaves behind. Hide and fly-back kinds are
        /// <see cref="PresentationPersistence.ReplaceSlot"/> too: they write the
        /// slot, with its default. A timed cinematic is a one-shot: the game
        /// ends it by itself once its hold is over.
        /// </summary>
        public static PresentationPersistence GetPersistence(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.Fade:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                case PresentationCommandKind.Tutorial:
                case PresentationCommandKind.HudVisibility:
                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.AudioSnapshot:
                case PresentationCommandKind.FormationAssign:
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return PresentationPersistence.ReplaceSlot;

                case PresentationCommandKind.FilterSet:
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.ActorCarry:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.ActorAnimatorParam:
                    return PresentationPersistence.KeyedSet;

                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                    return PresentationPersistence.OneShot;

                case PresentationCommandKind.SessionEnd:
                    return PresentationPersistence.Terminal;

                default:
                    return PresentationPersistence.None;
            }
        }

        /// <summary>
        /// Who applies the kind. A tutorial window records what one character
        /// has been taught, which is that character's own state. A shared
        /// presentation shows it to every participant, each for their own
        /// character: an applier opens the window on its own machine, which
        /// marks only the local character taught, and never writes another
        /// player's record. Hiding the HUD goes with holding a character, so
        /// it is for participants too. No kind is for the initiator alone.
        /// </summary>
        public static PresentationAudience GetAudience(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.SessionEnd:
                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.Fade:
                case PresentationCommandKind.FilterSet:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.AudioSnapshot:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                case PresentationCommandKind.ActorCarry:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.FormationAssign:
                case PresentationCommandKind.ActorAnimatorParam:
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return PresentationAudience.AllObservers;

                case PresentationCommandKind.HudVisibility:
                case PresentationCommandKind.Tutorial:
                    return PresentationAudience.Participants;

                default:
                    return PresentationAudience.None;
            }
        }

        /// <summary>
        /// How a late peer is brought up to date. Kinds with a transition are
        /// replayed at its end state; a late peer must not sit through a fade or
        /// a camera flight that finished before it arrived.
        /// </summary>
        public static PresentationLateJoinRule GetLateJoinRule(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.FilterSet:
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.HudVisibility:
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.ActorCarry:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.FormationAssign:
                case PresentationCommandKind.ActorAnimatorParam:
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return PresentationLateJoinRule.Replay;

                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.Fade:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.AudioSnapshot:
                    return PresentationLateJoinRule.ReplayInstant;

                case PresentationCommandKind.SessionEnd:
                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.CornerTalkHide:
                case PresentationCommandKind.Tutorial:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                    return PresentationLateJoinRule.Skip;

                default:
                    return PresentationLateJoinRule.None;
            }
        }

        /// <summary>
        /// The durable state the kind writes, or
        /// <see cref="PresentationSlot.None"/> for a momentary, terminal or
        /// undefined kind. Show and hide of one thing share a slot.
        /// </summary>
        public static PresentationSlot GetSlot(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                    return PresentationSlot.Session;
                case PresentationCommandKind.Letterbox:
                    return PresentationSlot.Letterbox;
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                    return PresentationSlot.Camera;
                case PresentationCommandKind.Fade:
                    return PresentationSlot.Fade;
                case PresentationCommandKind.FilterSet:
                    return PresentationSlot.Filters;
                case PresentationCommandKind.IllustrationShow:
                    return PresentationSlot.Illustration;
                case PresentationCommandKind.IllustrationPanel:
                    return PresentationSlot.IllustrationPanel;
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                    return PresentationSlot.Subtitle;
                case PresentationCommandKind.PerspectiveText:
                    return PresentationSlot.PerspectiveText;
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                    return PresentationSlot.CornerTalk;
                case PresentationCommandKind.Tutorial:
                    return PresentationSlot.Tutorial;
                case PresentationCommandKind.HudVisibility:
                    return PresentationSlot.Hud;
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                    return PresentationSlot.LoopingSounds;
                case PresentationCommandKind.MusicOverride:
                    return PresentationSlot.MusicOverrides;
                case PresentationCommandKind.AudioMixer:
                    return PresentationSlot.Mixer;
                case PresentationCommandKind.PlaylistPause:
                    return PresentationSlot.Playlists;
                case PresentationCommandKind.AmbientPlay:
                    return PresentationSlot.Ambient;
                case PresentationCommandKind.AudioGroupVolume:
                    return PresentationSlot.GroupVolumes;
                case PresentationCommandKind.AudioSnapshot:
                    return PresentationSlot.MixerSnapshot;
                case PresentationCommandKind.ActorCarry:
                    return PresentationSlot.ActorCarry;
                case PresentationCommandKind.ActorFinalPose:
                    return PresentationSlot.ActorFinalPose;
                case PresentationCommandKind.FormationAssign:
                    return PresentationSlot.Formation;
                case PresentationCommandKind.ActorAnimatorParam:
                    return PresentationSlot.ActorAnimatorParams;
                case PresentationCommandKind.EnvironmentState:
                    return PresentationSlot.EnvironmentState;
                case PresentationCommandKind.EnvironmentPreset:
                    return PresentationSlot.EnvironmentPreset;
                case PresentationCommandKind.PseudoTime:
                    return PresentationSlot.PseudoTime;
                case PresentationCommandKind.WeatherOverride:
                    return PresentationSlot.Weather;
                default:
                    return PresentationSlot.None;
            }
        }

        /// <summary>
        /// The parts the kind's body carries, in the fixed order of
        /// <see cref="PresentationCommandFields"/>. This table is the body
        /// layout: the model and the codec both read it and neither repeats it.
        /// An undefined kind carries nothing, and is refused before this matters.
        /// </summary>
        public static PresentationCommandFields GetFields(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                    return PresentationCommandFields.Name | PresentationCommandFields.Vector;
                case PresentationCommandKind.SessionEnd:
                    return PresentationCommandFields.Id;
                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.CornerTalkHide:
                    return PresentationCommandFields.None;
                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.AudioMixer:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Duration;
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraCinematicFly:
                    return PresentationCommandFields.Duration | PresentationCommandFields.Vector |
                           PresentationCommandFields.Actor | PresentationCommandFields.Name |
                           PresentationCommandFields.Member;
                case PresentationCommandKind.CameraFlyBack:
                    return PresentationCommandFields.Duration;
                case PresentationCommandKind.CameraCinematics:
                    return PresentationCommandFields.Duration | PresentationCommandFields.Actor |
                           PresentationCommandFields.Member;
                case PresentationCommandKind.HudVisibility:
                    return PresentationCommandFields.Flag;
                case PresentationCommandKind.Fade:
                    return PresentationCommandFields.Mode | PresentationCommandFields.Duration |
                           PresentationCommandFields.Color;
                case PresentationCommandKind.FilterSet:
                    return PresentationCommandFields.Mode | PresentationCommandFields.Flag;
                case PresentationCommandKind.IllustrationShow:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Duration |
                           PresentationCommandFields.Name;
                case PresentationCommandKind.PerspectiveText:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Text;
                case PresentationCommandKind.SubtitleShow:
                    return PresentationCommandFields.Text;
                case PresentationCommandKind.CornerTalk:
                    return PresentationCommandFields.Mode | PresentationCommandFields.Name |
                           PresentationCommandFields.Text;
                case PresentationCommandKind.Tutorial:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Id;
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.EnvironmentState:
                    return PresentationCommandFields.Mode;
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.EnvironmentPreset:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Name;
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.AmbientPlay:
                    return PresentationCommandFields.Name;
                case PresentationCommandKind.AudioGroupVolume:
                    return PresentationCommandFields.Duration | PresentationCommandFields.Name |
                           PresentationCommandFields.Value;
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.AudioSnapshot:
                    return PresentationCommandFields.Duration | PresentationCommandFields.Name;
                case PresentationCommandKind.EffectOneShot:
                    return PresentationCommandFields.Vector | PresentationCommandFields.Name;
                case PresentationCommandKind.EffectBubble:
                    return PresentationCommandFields.Mode | PresentationCommandFields.Vector |
                           PresentationCommandFields.Text | PresentationCommandFields.Member;
                case PresentationCommandKind.ActorWalkTo:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Vector |
                           PresentationCommandFields.Actor | PresentationCommandFields.Member;
                case PresentationCommandKind.ActorFacing:
                    return PresentationCommandFields.Vector | PresentationCommandFields.Actor |
                           PresentationCommandFields.Member;
                case PresentationCommandKind.ActorAnimation:
                    return PresentationCommandFields.Actor | PresentationCommandFields.Name |
                           PresentationCommandFields.Member;
                case PresentationCommandKind.ActorCarry:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Actor |
                           PresentationCommandFields.Name | PresentationCommandFields.Member;
                case PresentationCommandKind.ActorFinalPose:
                    return PresentationCommandFields.Vector | PresentationCommandFields.Actor |
                           PresentationCommandFields.Name | PresentationCommandFields.Member;
                case PresentationCommandKind.FormationAssign:
                    return PresentationCommandFields.Id | PresentationCommandFields.Vector |
                           PresentationCommandFields.Roster;
                case PresentationCommandKind.ActorAnimatorParam:
                    return PresentationCommandFields.Mode | PresentationCommandFields.Actor |
                           PresentationCommandFields.Name | PresentationCommandFields.Value |
                           PresentationCommandFields.Member;
                case PresentationCommandKind.PseudoTime:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Value;
                case PresentationCommandKind.WeatherOverride:
                    return PresentationCommandFields.Flag | PresentationCommandFields.Vector;
                default:
                    return PresentationCommandFields.None;
            }
        }

        /// <summary>
        /// The carried parts that must hold a value: a non-empty name or text.
        /// A mode, an id and a roster are required wherever they are carried,
        /// because zero is the refused value of all three. A command missing a
        /// required part would name nothing, so it is refused when built and
        /// when decoded instead of being applied to whatever a receiver would
        /// default to. A value, like a flag, a duration, a colour and a
        /// vector, is never required: its zero is a real value.
        ///
        /// Some kinds need a part in some forms only, which a per-kind table
        /// cannot say, so the command model checks them and this table lists
        /// none of those parts. A music override that turns on names its
        /// track, while one that turns off without a name is the stop-all
        /// form. The kinds that name a target name it in one of the forms
        /// their kind allows: the actor kinds and a timed cinematic name a
        /// world object or a session member, exactly one, and a cinematic
        /// flight a world object, a member or a named scene object. So no
        /// kind lists the actor here, although a required actor would be a
        /// non-zero unique id.
        /// </summary>
        public static PresentationCommandFields GetRequiredFields(PresentationCommandKind kind)
        {
            PresentationCommandFields always = GetFields(kind) &
                (PresentationCommandFields.Mode | PresentationCommandFields.Id |
                 PresentationCommandFields.Roster);
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.AudioSnapshot:
                case PresentationCommandKind.EffectOneShot:
                    return always | PresentationCommandFields.Name;
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.EffectBubble:
                    return always | PresentationCommandFields.Text;
                case PresentationCommandKind.ActorAnimation:
                case PresentationCommandKind.ActorAnimatorParam:
                    return always | PresentationCommandFields.Name;
                default:
                    return always;
            }
        }

        /// <summary>
        /// True for the form of a kind that holds nothing: the environment
        /// kinds' "follow this machine's own world state". Such a command
        /// returns its slot to the default and must carry nothing else, so
        /// that one meaning has one form. False for every other command,
        /// including every other kind.
        /// </summary>
        public static bool IsReleasedForm(PresentationCommandKind kind, byte mode, bool flag)
        {
            switch (kind)
            {
                case PresentationCommandKind.EnvironmentState:
                    return mode == (byte)PresentationEnvironmentState.Released;
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return !flag;
                default:
                    return false;
            }
        }
    }
}
