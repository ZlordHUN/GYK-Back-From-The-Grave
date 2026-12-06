using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The things a presentation can leave changed on one machine, each of which
    /// has to be put back when the presentation ends, however it ends.
    ///
    /// They are restores, not slots: several kinds can owe the same restore, and
    /// some restores (control, observed movement, formation dummies, a player's
    /// pose, actor puppets) belong to effects the machine applies around a
    /// command, not to a value a checkpoint keeps. A restore must be safe to run
    /// when there turns out to be nothing to put back, because the kind-level
    /// table errs towards owing one.
    /// </summary>
    [Flags]
    public enum PresentationCleanupObligation : uint
    {
        None = 0,
        /// <summary>Give the held characters their control back.</summary>
        Control = 1U << 0,
        Letterbox = 1U << 1,
        /// <summary>Return the camera to the player: target, cinematic and shake.</summary>
        Camera = 1U << 2,
        Fade = 1U << 3,
        /// <summary>
        /// Take off the filter layers the presentation added. Unlike the
        /// others it is owed by layer: the ledger counts the layers of each
        /// filter, and each one is released once.
        /// </summary>
        Filters = 1U << 4,
        /// <summary>The illustration and the panel it is shown on.</summary>
        Illustration = 1U << 5,
        Subtitle = 1U << 6,
        PerspectiveText = 1U << 7,
        CornerTalk = 1U << 8,
        Tutorial = 1U << 9,
        Hud = 1U << 10,
        /// <summary>
        /// Music overrides, a track the scene started, paused playlists and
        /// the ambient playlist.
        /// </summary>
        Music = 1U << 11,
        LoopingSounds = 1U << 12,
        /// <summary>The low-pass and the mixer snapshot.</summary>
        Mixer = 1U << 13,
        /// <summary>Release the movement an observer mirrors for the scene.</summary>
        ObservedMovement = 1U << 14,
        /// <summary>Remove the stand-ins a formation placed.</summary>
        FormationDummies = 1U << 15,
        /// <summary>
        /// Return a player character from the pose or place the scene gave it:
        /// its position, facing, animation and control.
        /// </summary>
        PlayerPose = 1U << 16,
        /// <summary>Hand the actors the scene drove back to their own behaviour.</summary>
        ActorPuppets = 1U << 17,
        CarriedProps = 1U << 18,
        /// <summary>
        /// Return the environment engine's state, the preset and the weather to
        /// this machine's own world.
        /// </summary>
        Environment = 1U << 19,
        /// <summary>
        /// Return this machine's own world clock to the screen and let the time
        /// lane install it again.
        /// </summary>
        Clock = 1U << 20,
        /// <summary>Deactivate the intro object.</summary>
        Intro = 1U << 21,
        /// <summary>Return each sound group the scene faded to its own volume.</summary>
        GroupVolume = 1U << 22
    }

    /// <summary>
    /// Why a presentation ended. Thirteen causes, because each is a different
    /// path through the code, and every one of them has to reach the same
    /// cleanup.
    /// </summary>
    public enum PresentationEndCause : byte
    {
        /// <summary>No cause. An end without a cause is refused.</summary>
        None = 0,
        /// <summary>The script ran to its end.</summary>
        Completed = 1,
        /// <summary>The presentation was skipped by whoever may skip it.</summary>
        Skipped = 2,
        /// <summary>Its owner, or the host on the owner's behalf, cancelled it.</summary>
        Cancelled = 3,
        /// <summary>It could not continue: a command was refused, a gap was found.</summary>
        Failed = 4,
        TimedOut = 5,
        /// <summary>The owning peer left, was kicked or was declared lost.</summary>
        OwnerLeft = 6,
        AdmissionChanged = 7,
        SceneTransition = 8,
        Load = 9,
        LobbyExit = 10,
        EpochChanged = 11,
        /// <summary>It lost an arbitration to another presentation.</summary>
        Superseded = 12,
        /// <summary>The channel was resynchronised and the presentation is rebuilt from a summary.</summary>
        Resync = 13
    }

    /// <summary>
    /// The closed set of end causes and their translations, each an exhaustive
    /// switch whose default is the refused value.
    /// </summary>
    public static class PresentationEndCauses
    {
        /// <summary>The number of defined causes; a test counts the switch against it.</summary>
        public const int DefinedCount = 13;

        public static bool IsDefined(PresentationEndCause cause)
        {
            switch (cause)
            {
                case PresentationEndCause.Completed:
                case PresentationEndCause.Skipped:
                case PresentationEndCause.Cancelled:
                case PresentationEndCause.Failed:
                case PresentationEndCause.TimedOut:
                case PresentationEndCause.OwnerLeft:
                case PresentationEndCause.AdmissionChanged:
                case PresentationEndCause.SceneTransition:
                case PresentationEndCause.Load:
                case PresentationEndCause.LobbyExit:
                case PresentationEndCause.EpochChanged:
                case PresentationEndCause.Superseded:
                case PresentationEndCause.Resync:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The peer-record release reason an end cause is logged and released
        /// under, so a presentation kept in a peer record table needs no second
        /// vocabulary of reasons. The record table has no word for a skip, a
        /// failure or a resync: a skip and a failure are both an end somebody
        /// decided on before completion, so they are released as cancelled, and
        /// a resync replaces the state the record was made in, as an epoch
        /// change does. Every other cause has its own reason.
        /// </summary>
        public static PeerRecordReleaseReason ToReleaseReason(PresentationEndCause cause)
        {
            switch (cause)
            {
                case PresentationEndCause.Completed:
                    return PeerRecordReleaseReason.Completed;
                case PresentationEndCause.Skipped:
                case PresentationEndCause.Cancelled:
                case PresentationEndCause.Failed:
                    return PeerRecordReleaseReason.Cancelled;
                case PresentationEndCause.TimedOut:
                    return PeerRecordReleaseReason.TimedOut;
                case PresentationEndCause.OwnerLeft:
                    return PeerRecordReleaseReason.PeerLeft;
                case PresentationEndCause.AdmissionChanged:
                    return PeerRecordReleaseReason.AdmissionChanged;
                case PresentationEndCause.SceneTransition:
                    return PeerRecordReleaseReason.SceneTransition;
                case PresentationEndCause.Load:
                    return PeerRecordReleaseReason.Load;
                case PresentationEndCause.LobbyExit:
                    return PeerRecordReleaseReason.LobbyExit;
                case PresentationEndCause.EpochChanged:
                case PresentationEndCause.Resync:
                    return PeerRecordReleaseReason.EpochChanged;
                case PresentationEndCause.Superseded:
                    return PeerRecordReleaseReason.Superseded;
                default:
                    return PeerRecordReleaseReason.None;
            }
        }

        /// <summary>
        /// The end cause a record table's release callback begins the cleanup
        /// with. A record withdrawn because a dependent store had no room never
        /// ran to an end of its own, so it ends as failed.
        /// </summary>
        public static PresentationEndCause FromReleaseReason(PeerRecordReleaseReason reason)
        {
            switch (reason)
            {
                case PeerRecordReleaseReason.Completed:
                    return PresentationEndCause.Completed;
                case PeerRecordReleaseReason.Cancelled:
                    return PresentationEndCause.Cancelled;
                case PeerRecordReleaseReason.TimedOut:
                    return PresentationEndCause.TimedOut;
                case PeerRecordReleaseReason.PeerLeft:
                    return PresentationEndCause.OwnerLeft;
                case PeerRecordReleaseReason.AdmissionChanged:
                    return PresentationEndCause.AdmissionChanged;
                case PeerRecordReleaseReason.SceneTransition:
                    return PresentationEndCause.SceneTransition;
                case PeerRecordReleaseReason.Load:
                    return PresentationEndCause.Load;
                case PeerRecordReleaseReason.LobbyExit:
                    return PresentationEndCause.LobbyExit;
                case PeerRecordReleaseReason.EpochChanged:
                    return PresentationEndCause.EpochChanged;
                case PeerRecordReleaseReason.Superseded:
                    return PresentationEndCause.Superseded;
                case PeerRecordReleaseReason.CapacityRefused:
                    return PresentationEndCause.Failed;
                default:
                    return PresentationEndCause.None;
            }
        }

        /// <summary>
        /// The code an ending command carries for a cause; zero, which no
        /// command may carry, for a cause that is not defined.
        /// </summary>
        public static ushort ToCode(PresentationEndCause cause)
        {
            return IsDefined(cause) ? (ushort)cause : (ushort)0;
        }

        /// <summary>
        /// The cause an ending command's code names, or
        /// <see cref="PresentationEndCause.None"/> for a code that names none.
        /// The presentation has ended all the same; a receiver that does not
        /// know why still owes the whole cleanup.
        /// </summary>
        public static PresentationEndCause FromCode(ushort code)
        {
            if (code > byte.MaxValue)
                return PresentationEndCause.None;

            PresentationEndCause cause = (PresentationEndCause)code;
            return IsDefined(cause) ? cause : PresentationEndCause.None;
        }
    }

    /// <summary>
    /// Which restore each command kind owes, as one exhaustive switch whose
    /// default owes nothing.
    /// </summary>
    public static class PresentationCleanupObligations
    {
        /// <summary>Every defined obligation; a bit outside it names nothing.</summary>
        public const PresentationCleanupObligation All =
            PresentationCleanupObligation.Control |
            PresentationCleanupObligation.Letterbox |
            PresentationCleanupObligation.Camera |
            PresentationCleanupObligation.Fade |
            PresentationCleanupObligation.Filters |
            PresentationCleanupObligation.Illustration |
            PresentationCleanupObligation.Subtitle |
            PresentationCleanupObligation.PerspectiveText |
            PresentationCleanupObligation.CornerTalk |
            PresentationCleanupObligation.Tutorial |
            PresentationCleanupObligation.Hud |
            PresentationCleanupObligation.Music |
            PresentationCleanupObligation.LoopingSounds |
            PresentationCleanupObligation.Mixer |
            PresentationCleanupObligation.ObservedMovement |
            PresentationCleanupObligation.FormationDummies |
            PresentationCleanupObligation.PlayerPose |
            PresentationCleanupObligation.ActorPuppets |
            PresentationCleanupObligation.CarriedProps |
            PresentationCleanupObligation.Environment |
            PresentationCleanupObligation.Clock |
            PresentationCleanupObligation.Intro |
            PresentationCleanupObligation.GroupVolume;

        /// <summary>True for a set of one or more defined obligations and nothing else.</summary>
        public static bool IsDefined(PresentationCleanupObligation obligations)
        {
            return obligations != PresentationCleanupObligation.None &&
                   (obligations & ~All) == PresentationCleanupObligation.None;
        }

        /// <summary>
        /// What applying a command of this kind makes the machine owe.
        ///
        /// The rule the table has to satisfy: a kind that leaves something
        /// behind (it replaces a slot or changes a set) owes at least one
        /// restore, the hide and stop kinds included, because a ledger that is
        /// told about the hide may not have been told about the show. A
        /// momentary kind may owe one too when ending in the middle of it would
        /// leave something changed: a cinematic, a shake, a started track, a
        /// walking or animated actor. Opening the presentation owes control,
        /// because the opening is what takes it. Only kinds that change
        /// nothing owe nothing.
        ///
        /// The answer is by kind alone, so it cannot tell a command that names
        /// a member from one that names a world object. The player-pose restore
        /// is therefore owed by every kind that can move, pose or hold a
        /// member's avatar: the six actor kinds and the formation. The timed
        /// cinematic owes it as a precaution. The camera flights and the
        /// bubble do not, because they only follow or mark an avatar and never
        /// move or pose it.
        /// </summary>
        public static PresentationCleanupObligation ForKind(PresentationCommandKind kind)
        {
            switch (kind)
            {
                case PresentationCommandKind.SessionBegin:
                    return PresentationCleanupObligation.Control;

                case PresentationCommandKind.Letterbox:
                    return PresentationCleanupObligation.Letterbox;

                // A flight only follows its target, a member's avatar included,
                // and never moves or poses it, so it owes no player-pose restore.
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.CameraShake:
                    return PresentationCleanupObligation.Camera;

                // A cinematic never moves or poses its target either; it owes
                // the player-pose restore as a precaution only.
                case PresentationCommandKind.CameraCinematics:
                    return PresentationCleanupObligation.Camera |
                           PresentationCleanupObligation.PlayerPose;

                case PresentationCommandKind.Fade:
                    return PresentationCleanupObligation.Fade;

                // The restore is counted by layer, which the ledger does itself.
                case PresentationCommandKind.FilterSet:
                    return PresentationCleanupObligation.Filters;

                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.IllustrationPanel:
                    return PresentationCleanupObligation.Illustration;

                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.SubtitleHide:
                    return PresentationCleanupObligation.Subtitle;

                case PresentationCommandKind.PerspectiveText:
                    return PresentationCleanupObligation.PerspectiveText;

                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.CornerTalkHide:
                    return PresentationCleanupObligation.CornerTalk;

                case PresentationCommandKind.Tutorial:
                    return PresentationCleanupObligation.Tutorial;

                case PresentationCommandKind.HudVisibility:
                    return PresentationCleanupObligation.Hud;

                // The intro switches the mixer snapshot, and the call behind it
                // stops every playlist unless told not to.
                case PresentationCommandKind.IntroPlay:
                    return PresentationCleanupObligation.Intro |
                           PresentationCleanupObligation.Music |
                           PresentationCleanupObligation.Mixer;

                case PresentationCommandKind.AudioCue:
                case PresentationCommandKind.AudioStop:
                    return PresentationCleanupObligation.LoopingSounds;

                case PresentationCommandKind.MusicOverride:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.AmbientPlay:
                    return PresentationCleanupObligation.Music;

                case PresentationCommandKind.AudioMixer:
                case PresentationCommandKind.AudioSnapshot:
                    return PresentationCleanupObligation.Mixer;

                case PresentationCommandKind.AudioGroupVolume:
                    return PresentationCleanupObligation.GroupVolume;

                // Each actor kind can move, pose or hold a member's avatar, so
                // each owes the player-pose restore beside its own.
                case PresentationCommandKind.ActorWalkTo:
                    return PresentationCleanupObligation.ObservedMovement |
                           PresentationCleanupObligation.ActorPuppets |
                           PresentationCleanupObligation.PlayerPose;

                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.ActorAnimatorParam:
                    return PresentationCleanupObligation.ActorPuppets |
                           PresentationCleanupObligation.PlayerPose;

                case PresentationCommandKind.ActorCarry:
                    return PresentationCleanupObligation.CarriedProps |
                           PresentationCleanupObligation.PlayerPose;

                case PresentationCommandKind.FormationAssign:
                    return PresentationCleanupObligation.FormationDummies |
                           PresentationCleanupObligation.PlayerPose;

                // The engine state, the preset and the weather are this
                // machine's world state, so the restore reads them from its own
                // world, never from the initiator's.
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.WeatherOverride:
                    return PresentationCleanupObligation.Environment;

                case PresentationCommandKind.PseudoTime:
                    return PresentationCleanupObligation.Clock;

                // Ending and cleaning up are what discharge the debt, and a
                // one-shot effect or bubble is over when it has played.
                case PresentationCommandKind.SessionEnd:
                case PresentationCommandKind.Cleanup:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                    return PresentationCleanupObligation.None;

                default:
                    return PresentationCleanupObligation.None;
            }
        }
    }

    /// <summary>
    /// What one machine owes for one presentation, and the single moment at
    /// which that debt is handed over.
    ///
    /// A presentation can end in thirteen ways, and several of them can fire for
    /// the same presentation: the owner leaves while the scene changes while the
    /// lobby closes. If each path restored what it thought was changed, some
    /// restores would run twice and some never. Here every path asks the same
    /// question, <see cref="TryBeginEnd"/>, and exactly one of them is answered
    /// with the debt; the others are answered with nothing and have nothing to
    /// do.
    ///
    /// The ledger records what is owed as effects are applied, so the debt is
    /// what this machine actually did, not what the script was expected to do.
    /// It holds no peer, session or presentation identity: it belongs to
    /// whatever record does.
    ///
    /// The filters are the one debt that is counted. The game stacks a layer
    /// for every "on", so each layer an applier adds is its own obligation,
    /// released once: by the presentation's own "off", by a cleanup, or by the
    /// restore at the end. The count, not the kind, says how many layers to
    /// take off, so a restore never takes off a layer the presentation did not
    /// add.
    /// </summary>
    public sealed class PresentationCleanupLedger
    {
        private PresentationCleanupObligation accrued;
        private PresentationCleanupObligation outstanding;
        private PresentationEndCause endCause;

        // The layers of each filter added and not yet released, by the filter's
        // number; entry zero is unused.
        private readonly int[] filterLayers = new int[PresentationCheckpointLimits.MaximumFilters + 1];

        /// <summary>Everything that was ever owed, discharged or not.</summary>
        public PresentationCleanupObligation Accrued { get { return accrued; } }

        /// <summary>What is still owed: accrued and not yet marked discharged.</summary>
        public PresentationCleanupObligation Outstanding { get { return outstanding; } }

        /// <summary>
        /// The cause the end began with; <see cref="PresentationEndCause.None"/>
        /// while the presentation is open. The first cause stays: a later one
        /// describes a path that found the work already taken.
        /// </summary>
        public PresentationEndCause EndCause { get { return endCause; } }

        public bool HasEnded { get { return endCause != PresentationEndCause.None; } }

        /// <summary>True once the end has begun and nothing is owed any more.</summary>
        public bool IsSettled
        {
            get { return HasEnded && outstanding == PresentationCleanupObligation.None; }
        }

        /// <summary>
        /// Record that an effect is about to be applied. False, with nothing
        /// recorded, for an empty or unlisted obligation and once the end has
        /// begun: the debt has been handed over, and an effect applied after
        /// that would be one nobody restores, so the caller must not apply it.
        /// </summary>
        public bool Accrue(PresentationCleanupObligation obligations)
        {
            if (HasEnded || !PresentationCleanupObligations.IsDefined(obligations))
                return false;

            accrued |= obligations;
            outstanding |= obligations;
            return true;
        }

        /// <summary>
        /// Record what a command of this kind owes. True when the command may
        /// be applied: its debt is recorded, or it owes none. False for an
        /// unlisted kind, for a kind that leaves something behind but for which
        /// the table names no restore, once the end has begun, and for a filter
        /// command, whose debt is its layers: the kind cannot tell an "on" from
        /// an "off" or one filter from another, so a filter is accounted by
        /// <see cref="TryAddFilterLayer"/> and <see cref="TryReleaseFilterLayer"/>.
        /// </summary>
        public bool AccrueFor(PresentationCommandKind kind)
        {
            if (HasEnded || !PresentationCommandPolicy.IsDefined(kind) ||
                kind == PresentationCommandKind.FilterSet)
            {
                return false;
            }

            PresentationCleanupObligation obligations =
                PresentationCleanupObligations.ForKind(kind);
            if (obligations != PresentationCleanupObligation.None)
                return Accrue(obligations);

            PresentationPersistence persistence =
                PresentationCommandPolicy.GetPersistence(kind);
            return persistence != PresentationPersistence.ReplaceSlot &&
                   persistence != PresentationPersistence.KeyedSet;
        }

        /// <summary>
        /// The layers of one filter this machine has added for the presentation
        /// and not yet released; zero for a value that is not a listed filter.
        /// Once the end has begun this is what the filter restore still has to
        /// take off, one <see cref="TryReleaseFilterLayer"/> for each.
        /// </summary>
        public int GetFilterLayersOwed(PresentationFilterKind filter)
        {
            return PresentationCommandPolicy.IsDefinedFilter(filter) ? filterLayers[(int)filter] : 0;
        }

        /// <summary>
        /// Record that a layer of this filter is about to be added, one more
        /// obligation. False, with nothing recorded, for a value that is not a
        /// listed filter, for a filter that already holds as many layers as a
        /// checkpoint takes, and once the end has begun: the debt has been
        /// handed over, and a layer added after that would be one nobody takes
        /// off, so the caller must not add it.
        /// </summary>
        public bool TryAddFilterLayer(PresentationFilterKind filter)
        {
            if (HasEnded || !PresentationCommandPolicy.IsDefinedFilter(filter) ||
                filterLayers[(int)filter] >= PresentationCheckpointLimits.MaximumFilterLayers)
            {
                return false;
            }

            filterLayers[(int)filter]++;
            accrued |= PresentationCleanupObligation.Filters;
            outstanding |= PresentationCleanupObligation.Filters;
            return true;
        }

        /// <summary>
        /// Record that a layer of this filter is about to be taken off, and
        /// answer whether the caller may take one off: true when the
        /// presentation added a layer of it that is still on, which is now
        /// released. False, with nothing recorded, when it owes none: an "off"
        /// with nothing of the presentation's to take off does nothing, and
        /// taking a layer off all the same would remove one the presentation
        /// did not add. The same call releases each layer a cleanup or the end
        /// hands over, one after another, and answers false once none is left,
        /// so no layer is released twice.
        /// </summary>
        public bool TryReleaseFilterLayer(PresentationFilterKind filter)
        {
            if (!PresentationCommandPolicy.IsDefinedFilter(filter) || filterLayers[(int)filter] == 0)
                return false;

            filterLayers[(int)filter]--;
            return true;
        }

        /// <summary>
        /// Begin the end. The first call with a defined cause is answered true
        /// with everything still owed, which may be nothing; every later call,
        /// whatever its cause, is answered false with nothing. A call without a
        /// defined cause is refused the same way and does not use up the first
        /// call: the debt is still there for a caller that names its cause. The
        /// filters are handed over as the <see cref="PresentationCleanupObligation.Filters"/>
        /// flag, and how many layers of each are still on is
        /// <see cref="GetFilterLayersOwed"/>.
        /// </summary>
        public bool TryBeginEnd(
            PresentationEndCause cause,
            out PresentationCleanupObligation obligations)
        {
            obligations = PresentationCleanupObligation.None;
            if (HasEnded || !PresentationEndCauses.IsDefined(cause))
                return false;

            endCause = cause;
            obligations = outstanding;
            return true;
        }

        /// <summary>
        /// Record that restores have run. True only when the end has begun and
        /// every named obligation was still owed; otherwise nothing changes, so
        /// a restore reported twice, or before the end, is visible to the
        /// caller instead of silently accepted. The filter restore is refused
        /// while a layer is still owed: it is discharged layer by layer, and
        /// naming it first would hide the layers left on.
        /// </summary>
        public bool MarkDischarged(PresentationCleanupObligation obligations)
        {
            if (!HasEnded || obligations == PresentationCleanupObligation.None ||
                (outstanding & obligations) != obligations ||
                ((obligations & PresentationCleanupObligation.Filters) != PresentationCleanupObligation.None &&
                 AnyFilterLayerOwed()))
            {
                return false;
            }

            outstanding &= ~obligations;
            return true;
        }

        private bool AnyFilterLayerOwed()
        {
            for (int filter = 1; filter < filterLayers.Length; filter++)
            {
                if (filterLayers[filter] != 0)
                    return true;
            }

            return false;
        }
    }
}
