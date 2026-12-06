namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why the applier policy would, or would not, apply one received
    /// presentation command on this machine. Shadow mode: nothing acts on
    /// the reason, and every frame that gets <see cref="PresentationApplierReason.Permitted"/>
    /// is still only counted.
    /// </summary>
    public enum PresentationApplierReason : byte
    {
        /// <summary>The unset value. The policy never answers it.</summary>
        None = 0,

        /// <summary>This machine would apply the command. Shadow mode applies nothing.</summary>
        Permitted = 1,

        /// <summary>The frame did not decode to a command.</summary>
        NoCommand = 2,

        /// <summary>
        /// The checkpoint did not take the command: a duplicate, a late or a
        /// gapped one, or one it refused, or one with no open presentation.
        /// </summary>
        NotAccepted = 3,

        /// <summary>
        /// No open presentation of the sender names the command, or the open
        /// one is not the one it names (stale, released, or of another epoch
        /// or world).
        /// </summary>
        NotCurrent = 4,

        /// <summary>The authenticated sender is not the owner of the presentation record.</summary>
        NotOwner = 5,

        /// <summary>The cutscene's catalog applier switch is off, or not in the catalog yet.</summary>
        CatalogSwitchOff = 6,

        /// <summary>
        /// The kind is not one an observer applies in this slice: an
        /// initiator-only kind, an actor, formation, effect or environment kind,
        /// or a kind with no write family.
        /// </summary>
        KindNotApplicable = 7,

        /// <summary>A filter command names a filter mode that is not defined.</summary>
        FilterUnknown = 8,

        /// <summary>A tutorial command names a code outside the closed table.</summary>
        TutorialUnknown = 9,

        /// <summary>
        /// A participant-only kind on a machine whose character the presentation
        /// does not hold, or a command that names a member who is not a
        /// participant. The receiver has no participant roster, so it withholds
        /// both.
        /// </summary>
        NotParticipant = 10
    }

    /// <summary>
    /// The write family of a kind. Screen, audio, filter and HUD writes are
    /// scoped to the open presentation record of their owner.
    /// </summary>
    public enum PresentationApplierWrite : byte
    {
        /// <summary>No observer write in this slice.</summary>
        None = 0,

        /// <summary>The presentation's own opening, end and cleanup.</summary>
        Lifecycle = 1,

        /// <summary>Letterbox, camera, fade, illustration, subtitle, perspective text, corner talk and intro.</summary>
        Screen = 2,

        /// <summary>Cues, music, ambient, mixer, playlists, group volume and snapshots.</summary>
        Audio = 3,

        /// <summary>The screen filter layers.</summary>
        Filter = 4,

        /// <summary>The HUD visibility, for participants only.</summary>
        Hud = 5,

        /// <summary>The tutorial window, for participants only.</summary>
        Tutorial = 6,

        /// <summary>
        /// A participant's own pose (decision 87): an ActorFinalPose that names a member. The member's machine
        /// applies it to its own character only, and only while the member is a participant (Decide's member rule).
        /// </summary>
        ParticipantPose = 7
    }

    /// <summary>
    /// Decides, without any native call, whether an observer would apply one
    /// received presentation command. It is the first applier rule set of
    /// the first native applier slice, and it stays shadow-only: the receiver
    /// counts each verdict and applies nothing.
    ///
    /// <list type="bullet">
    /// <item>The authenticated sender must be the owner of the open record the
    /// command names, and the record must be current.</item>
    /// <item>The cutscene's catalog switch must be on. The switch is read through
    /// <see cref="PresentationCatalogSwitch"/>, which the catalog registers at
    /// initialization. Off when nothing is registered and in the shipped catalog.</item>
    /// <item>Only kinds an observer applies are permitted: the audience is
    /// all observers or participants, and the kind has a write family. Actor,
    /// formation, effect and environment kinds are refused here.</item>
    /// <item>Participant kinds (the tutorial and the HUD) and any member a
    /// command names need the local machine, or the member, to be a
    /// participant.</item>
    /// <item>A tutorial code must be in the closed table, and a filter mode must
    /// be defined. A filter's layers are the cleanup ledger's, so this rule
    /// checks only the mode.</item>
    /// </list>
    /// </summary>
    public static class PresentationApplierPolicy
    {
        /// <summary>The number of reasons, for a count per reason.</summary>
        public const int ReasonCount = 11;

        /// <summary>
        /// The cutscene's catalog applier switch, read through
        /// <see cref="PresentationCatalogSwitch"/>. The catalog registers its
        /// reader; with none registered, or for a script it does not know, every
        /// cutscene is off. The shipped catalog sets no switch on.
        /// </summary>
        public static bool CatalogSwitchOn(string scriptName)
        {
            return PresentationCatalogSwitch.IsOn(scriptName);
        }

        /// <summary>
        /// The write family of a kind. Every kind a command can carry has one
        /// answer here; a kind with no family answers none.
        /// </summary>
        /// <summary>
        /// The observer write family of one command. An ActorFinalPose naming a member is a participant pose;
        /// one naming a world object has no observer write in this slice.
        /// </summary>
        public static PresentationApplierWrite WriteOfCommand(PresentationCommand command)
        {
            if (command != null && command.Kind == PresentationCommandKind.ActorFinalPose && command.MemberId != 0UL)
                return PresentationApplierWrite.ParticipantPose;
            return command == null ? PresentationApplierWrite.None : WriteOf(command.Kind);
        }

        public static PresentationApplierWrite WriteOf(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.SessionEnd:
                case PresentationCommandKind.Cleanup:
                    return PresentationApplierWrite.Lifecycle;

                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.Fade:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.IllustrationPanel:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                case PresentationCommandKind.IntroPlay:
                    return PresentationApplierWrite.Screen;

                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.AudioSnapshot:
                    return PresentationApplierWrite.Audio;

                case PresentationCommandKind.FilterSet:
                    return PresentationApplierWrite.Filter;

                case PresentationCommandKind.HudVisibility:
                    return PresentationApplierWrite.Hud;

                case PresentationCommandKind.Tutorial:
                    return PresentationApplierWrite.Tutorial;

                default:
                    // Actor, formation, effect and environment kinds, and the
                    // unset value, have no observer write in this slice.
                    return PresentationApplierWrite.None;
            }
        }

        /// <summary>
        /// The verdict for one received command. The receiver passes what it
        /// knows: whether the checkpoint took the command, whether the open
        /// record the command names is current and who owns it, the switch,
        /// and the participant facts it holds. Each rule answers in order, and
        /// the first that fails decides the reason.
        /// </summary>
        /// <param name="senderSteamId">The authenticated transport sender.</param>
        /// <param name="recordOwnerSteamId">The owner of the record the command names; zero when none.</param>
        /// <param name="recordIsCurrent">True when the command names the open record and its session and world.</param>
        /// <param name="checkpointTookCommand">True when the checkpoint applied, opened or closed on the command.</param>
        /// <param name="command">The decoded command, or null for a frame that did not decode.</param>
        /// <param name="catalogSwitchOn">The cutscene's switch, from <see cref="CatalogSwitchOn"/>.</param>
        /// <param name="localIsParticipant">True when the local character is one the presentation holds.</param>
        /// <param name="participants">The members a command may name as participants; null names none.</param>
        public static PresentationApplierVerdict Decide(
            ulong senderSteamId,
            ulong recordOwnerSteamId,
            bool recordIsCurrent,
            bool checkpointTookCommand,
            PresentationCommand command,
            bool catalogSwitchOn,
            bool localIsParticipant,
            ulong[] participants)
        {
            if (command == null)
                return new PresentationApplierVerdict(PresentationApplierReason.NoCommand);

            if (!checkpointTookCommand)
                return new PresentationApplierVerdict(PresentationApplierReason.NotAccepted);

            if (!recordIsCurrent)
                return new PresentationApplierVerdict(PresentationApplierReason.NotCurrent);

            if (senderSteamId == 0UL || recordOwnerSteamId == 0UL || recordOwnerSteamId != senderSteamId)
                return new PresentationApplierVerdict(PresentationApplierReason.NotOwner);

            if (!catalogSwitchOn)
                return new PresentationApplierVerdict(PresentationApplierReason.CatalogSwitchOff);

            PresentationCommandKind kind = command.Kind;
            PresentationAudience audience = PresentationCommandPolicy.GetAudience(kind);
            bool observed = audience == PresentationAudience.AllObservers ||
                            audience == PresentationAudience.Participants;
            if (!observed || WriteOfCommand(command) == PresentationApplierWrite.None)
                return new PresentationApplierVerdict(PresentationApplierReason.KindNotApplicable);

            if (kind == PresentationCommandKind.FilterSet &&
                !PresentationCommandPolicy.IsDefinedFilter(command.FilterKind))
            {
                return new PresentationApplierVerdict(PresentationApplierReason.FilterUnknown);
            }

            if (kind == PresentationCommandKind.Tutorial)
            {
                string tutorialId;
                if (!PresentationTutorialPolicy.TryToNative(command.Id, out tutorialId))
                    return new PresentationApplierVerdict(PresentationApplierReason.TutorialUnknown);
            }

            if (audience == PresentationAudience.Participants && !localIsParticipant)
                return new PresentationApplierVerdict(PresentationApplierReason.NotParticipant);

            if (command.MemberId != 0UL && !ContainsMember(participants, command.MemberId))
                return new PresentationApplierVerdict(PresentationApplierReason.NotParticipant);

            return new PresentationApplierVerdict(PresentationApplierReason.Permitted);
        }

        private static bool ContainsMember(ulong[] participants, ulong member)
        {
            if (participants == null)
                return false;

            for (int index = 0; index < participants.Length; index++)
            {
                if (participants[index] == member)
                    return true;
            }

            return false;
        }
    }

    /// <summary>The verdict of <see cref="PresentationApplierPolicy.Decide"/> for one command.</summary>
    public readonly struct PresentationApplierVerdict
    {
        /// <summary>Why the command is or is not applied.</summary>
        public readonly PresentationApplierReason Reason;

        internal PresentationApplierVerdict(PresentationApplierReason reason)
        {
            Reason = reason;
        }

        /// <summary>True only when the policy would apply the command here.</summary>
        public bool Permitted
        {
            get { return Reason == PresentationApplierReason.Permitted; }
        }
    }
}
