using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What <see cref="PresentationShadowEmitter"/> did with one command.</summary>
    public enum PresentationShadowEmit : byte
    {
        /// <summary>
        /// Nothing to send: no presentation is open, another one still is, or
        /// the command would change nothing that the presentation holds.
        /// </summary>
        None = 0,

        /// <summary>A frame is ready to send, and the emitter's own checkpoint took the command.</summary>
        Frame = 1,

        /// <summary>
        /// The command could not be built, or the emitter's checkpoint refused
        /// it. Nothing changed, and the next command takes its sequence, so a
        /// receiver sees no gap.
        /// </summary>
        Withheld = 2,

        /// <summary>Over one of the emitter's caps: dropped, counted, and nothing changed.</summary>
        OverCap = 3
    }

    /// <summary>
    /// The HUD as a player sees it, from the two states the game keeps for it.
    /// The HUD object has an active flag, which only <c>Flow_HUDEnable</c>
    /// sets, and its panel has an alpha, which <c>Flow_PlayerEnable</c> and
    /// <c>Flow_AffectCinematic</c> set to full or to nothing. An inactive
    /// object draws nothing whatever its alpha, and an active one with no alpha
    /// draws nothing either, so the HUD is on screen exactly when it is active
    /// and its alpha is full, and hidden when either is not. The command has
    /// one flag, "hidden", which is that combination. Both states start on: a
    /// presentation is judged against a HUD that is shown, as the checkpoint
    /// is.
    /// </summary>
    public readonly struct PresentationHudState
    {
        public readonly bool ObjectActive;
        public readonly bool AlphaShown;

        public PresentationHudState(bool objectActive, bool alphaShown)
        {
            ObjectActive = objectActive;
            AlphaShown = alphaShown;
        }

        /// <summary>A shown HUD: the object active and its alpha full.</summary>
        public static PresentationHudState Initial
        {
            get { return new PresentationHudState(true, true); }
        }

        /// <summary>Whether the HUD is off the screen: its object is inactive or its alpha is nothing.</summary>
        public bool Hidden
        {
            get { return !ObjectActive || !AlphaShown; }
        }

        public PresentationHudState WithObjectActive(bool active)
        {
            return new PresentationHudState(active, AlphaShown);
        }

        public PresentationHudState WithAlphaShown(bool shown)
        {
            return new PresentationHudState(ObjectActive, shown);
        }
    }

    /// <summary>
    /// The account of one presentation an emitter sent, written once, when
    /// it ends or is dropped.
    /// </summary>
    public readonly struct PresentationShadowEmission
    {
        public readonly uint PresentationId;
        public readonly string ScriptName;

        /// <summary>The code of the end that was sent; zero when the presentation was dropped without one.</summary>
        public readonly ushort EndCauseCode;

        public readonly uint SequenceFloor;

        /// <summary>The frames made for the presentation, its opening and end included.</summary>
        public readonly int Frames;

        public readonly int Withheld;
        public readonly int OverCap;

        /// <summary>Frames the transport reported it could not hand to every member.</summary>
        public readonly int Unsent;

        /// <summary>Openings refused by the opening cap since the previous presentation began.</summary>
        public readonly int SkippedOpenings;

        /// <summary>
        /// The most reliable sends the lane spent in one second, ending at one
        /// of the presentation's frames: a frame costs one send per member it
        /// goes to, and earlier frames of that second count too.
        /// </summary>
        public readonly int PeakSends;

        internal PresentationShadowEmission(
            uint presentationId,
            string scriptName,
            ushort endCauseCode,
            uint sequenceFloor,
            int frames,
            int withheld,
            int overCap,
            int unsent,
            int skippedOpenings,
            int peakSends)
        {
            PresentationId = presentationId;
            ScriptName = scriptName ?? "";
            EndCauseCode = endCauseCode;
            SequenceFloor = sequenceFloor;
            Frames = frames;
            Withheld = withheld;
            OverCap = overCap;
            Unsent = unsent;
            SkippedOpenings = skippedOpenings;
            PeakSends = peakSends;
        }

        internal static PresentationShadowEmission WithUnsent(
            PresentationShadowEmission summary)
        {
            return new PresentationShadowEmission(
                summary.PresentationId,
                summary.ScriptName,
                summary.EndCauseCode,
                summary.SequenceFloor,
                summary.Frames,
                summary.Withheld,
                summary.OverCap,
                summary.Unsent == int.MaxValue ? int.MaxValue : summary.Unsent + 1,
                summary.SkippedOpenings,
                summary.PeakSends);
        }

        internal static PresentationShadowEmission WithoutEndAndUnsent(
            PresentationShadowEmission summary)
        {
            return new PresentationShadowEmission(
                summary.PresentationId,
                summary.ScriptName,
                0,
                summary.SequenceFloor,
                summary.Frames,
                summary.Withheld,
                summary.OverCap,
                summary.Unsent == int.MaxValue ? int.MaxValue : summary.Unsent + 1,
                summary.SkippedOpenings,
                summary.PeakSends);
        }

        /// <summary>True for the default value, which names no presentation.</summary>
        public bool IsEmpty
        {
            get { return PresentationId == 0U; }
        }

        /// <summary>One line for a log; the script name is escaped as a received one is.</summary>
        public string Describe()
        {
            string text = "presentation " + PresentationId + " '" + PresentationShadowText.Printable(ScriptName) + "' " +
                          (EndCauseCode != 0
                              ? "ended " + PresentationShadowText.DescribeEnd(EndCauseCode)
                              : "dropped without an end") +
                          ": floor " + SequenceFloor +
                          ", frames " + Frames +
                          ", withheld " + Withheld +
                          ", over the cap " + OverCap +
                          ", unsent " + Unsent +
                          ", busiest second " + PeakSends + " sends";
            return SkippedOpenings > 0
                ? text + ", " + SkippedOpenings + " earlier opening(s) over the cap"
                : text;
        }
    }

    /// <summary>
    /// The sending half of the presentation command lane in shadow mode. The
    /// initiator of a cutscene asks it for the frame of each command it
    /// observes; it builds the command, offers it to a checkpoint of its own
    /// and returns a frame only when that checkpoint took it, so the commands
    /// it sends are exactly the ones its checkpoint holds, and a receiver
    /// that takes every frame holds the same state.
    ///
    /// <list type="bullet">
    /// <item>One presentation is open at a time. Presentation ids count from
    /// one in each session epoch and are never reused in it.</item>
    /// <item>A command it refuses is withheld and its sequence is used by the
    /// next one, so withholding never shows as a gap.</item>
    /// <item>It spends at most <see cref="MaximumSendsPerSecond"/> reliable
    /// sends in any one second, a frame costing one send per member it goes
    /// to, sends at most <see cref="MaximumCommandsPerPresentation"/>
    /// commands per presentation, and opens at most
    /// <see cref="MaximumOpeningsPerMinute"/> presentations a minute. What
    /// exceeds a cap is dropped and counted. The opening and the end are
    /// never dropped by the per-second or per-presentation cap, because
    /// without them a receiver could not open or close the presentation, but
    /// they are charged to the per-second budget, and every command leaves
    /// room in it for the end. The caps are a courtesy of the sender; a
    /// receiver bounds every sender itself.</item>
    /// <item>It applies nothing and reads no clock, log, engine or transport:
    /// the caller passes the time and the number of members a frame goes to,
    /// and sends the frames.</item>
    /// </list>
    /// </summary>
    public sealed class PresentationShadowEmitter
    {
        /// <summary>
        /// Reliable sends the lane spends in any one second. A frame costs one
        /// send per member it goes to, as the transport counts the thirty
        /// reliable sends a second it allows the whole process on the native
        /// fallback route, which every lane and every recipient share; ten is
        /// a third of them. Each command leaves room for the presentation's
        /// end, so one presentation's frames stay within the budget in every
        /// second, and only the openings and ends of further presentations in
        /// the same second, which the opening cap bounds, can add to it.
        /// </summary>
        public const int MaximumSendsPerSecond = 10;

        /// <summary>
        /// Commands of one presentation, its opening and end aside: nearly two
        /// minutes at the fastest pace the send budget allows, nine commands a
        /// second to one other player.
        /// </summary>
        public const int MaximumCommandsPerPresentation = 1024;

        /// <summary>
        /// Presentations opened per minute. A cutscene takes seconds at the
        /// least, so a well-behaved initiator stays far below this.
        /// </summary>
        public const int MaximumOpeningsPerMinute = 12;

        public const float SendWindowSeconds = 1f;
        public const float OpeningWindowSeconds = 60f;

        /// <summary>
        /// The frames the send window remembers: every frame one second can
        /// hold. The budget admits at most nine commands a second, and the
        /// opening cap at most twenty-four openings, where two of its minutes
        /// meet, each with an end, and one end more; sixty-four holds them all.
        /// </summary>
        private const int RememberedFrames = 64;

        // The frames of the last second: when each was handed out and the
        // sends it cost. Kept across presentations, as the transport's own
        // budget is.
        private readonly float[] sentAt = new float[RememberedFrames];
        private readonly int[] sentCost = new int[RememberedFrames];
        private int nextSent;

        // The session epoch the presentation ids count in, and the last id.
        private ulong countedEpoch;
        private uint lastPresentationId;

        private PresentationCheckpointState checkpoint;
        private PresentationHudState hud = PresentationHudState.Initial;
        private string scriptName;
        private float openingWindowStartedAt;
        private int openingsInWindow;
        private int commands;
        private int frames;
        private int withheld;
        private int overCap;
        private int unsent;
        private int skippedOpenings;
        private int reportedSkippedOpenings;
        private int peakSends;

        public bool IsOpen
        {
            get { return checkpoint != null; }
        }

        /// <summary>The open presentation's id; zero when none is open.</summary>
        public uint PresentationId
        {
            get { return checkpoint == null ? 0U : checkpoint.PresentationId; }
        }

        /// <summary>The open presentation's session epoch; zero when none is open.</summary>
        public ulong SessionEpoch
        {
            get { return checkpoint == null ? 0UL : checkpoint.SessionEpoch; }
        }

        /// <summary>The open presentation's sequence floor; zero when none is open.</summary>
        public uint SequenceFloor
        {
            get { return checkpoint == null ? 0U : checkpoint.SequenceFloor; }
        }

        /// <summary>
        /// The native fade's direction in the vocabulary's words. The game's
        /// <c>PlayFade(true)</c> is what <c>CameraTools.Fade</c> calls, which
        /// covers the screen, and <c>PlayFade(false)</c> is what
        /// <c>UnFade</c> calls, which reveals it.
        /// </summary>
        public static PresentationFadeMode FadeModeOf(bool nativeFadeIn)
        {
            return nativeFadeIn ? PresentationFadeMode.Cover : PresentationFadeMode.Reveal;
        }

        /// <summary>
        /// A transition time the vocabulary can carry: below zero is zero and
        /// above the ceiling is the ceiling. Not a number cannot be carried.
        /// </summary>
        public static bool TryClampSeconds(float seconds, out float clamped)
        {
            clamped = 0f;
            if (float.IsNaN(seconds))
                return false;

            clamped = seconds < 0f
                ? 0f
                : seconds > PresentationCommand.MaximumDurationSeconds
                    ? PresentationCommand.MaximumDurationSeconds
                    : seconds;
            return true;
        }

        /// <summary>
        /// A name, object id or tag a command can carry as a fallback address:
        /// itself when the command's identifier rule takes it (it fits and holds
        /// no control, format, line or paragraph separator character), otherwise
        /// empty.
        /// </summary>
        public static string AsIdentifier(string value)
        {
            return PresentationCommand.IsCarriableIdentifier(value) ? value : "";
        }

        /// <summary>
        /// Open a presentation of <paramref name="ownerSteamId"/>, this player,
        /// in <paramref name="sessionEpoch"/>, for frames that go to
        /// <paramref name="recipients"/> members. None while another is open:
        /// the caller ends that one first.
        /// </summary>
        public PresentationShadowEmit TryBegin(
            ulong sessionEpoch,
            ulong ownerSteamId,
            string presentationScript,
            float x,
            float y,
            float z,
            float now,
            int recipients,
            out byte[] frame)
        {
            frame = null;
            if (checkpoint != null)
                return PresentationShadowEmit.None;
            if (sessionEpoch == 0UL || ownerSteamId == 0UL)
                return PresentationShadowEmit.Withheld;

            uint last = sessionEpoch == countedEpoch ? lastPresentationId : 0U;
            if (last == uint.MaxValue)
                return PresentationShadowEmit.Withheld;

            uint id = last + 1U;
            PresentationCommand opening;
            PresentationCheckpointState state;
            byte[] built;
            if (!PresentationCommand.TrySessionBegin(
                    sessionEpoch, id, 1U, presentationScript, x, y, z, out opening) ||
                !PresentationCheckpointState.TryCreate(sessionEpoch, ownerSteamId, id, true, out state) ||
                !PresentationCommandCodec.TryEncode(opening, out built) ||
                state.Apply(ownerSteamId, opening) != PresentationApply.Applied)
            {
                return PresentationShadowEmit.Withheld;
            }

            if (!PresentationShadowReceiver.Take(ref openingWindowStartedAt, ref openingsInWindow, now,
                    OpeningWindowSeconds, MaximumOpeningsPerMinute))
            {
                PresentationShadowReceiver.Bump(ref skippedOpenings);
                return PresentationShadowEmit.OverCap;
            }

            countedEpoch = sessionEpoch;
            lastPresentationId = id;
            checkpoint = state;
            hud = PresentationHudState.Initial;
            scriptName = presentationScript;
            commands = 0;
            frames = 1;
            withheld = 0;
            overCap = 0;
            unsent = 0;
            reportedSkippedOpenings = skippedOpenings;
            skippedOpenings = 0;
            peakSends = 0;
            Charge(now, SendCost(recipients));
            frame = built;
            return PresentationShadowEmit.Frame;
        }

        public PresentationShadowEmit TryLetterbox(bool on, float seconds, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(seconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryLetterbox(epoch, id, sequence, on, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A native fade. A fade the game starts without a time uses its
        /// camera component's own setting, which these sources do not show, so
        /// it is sent with no transition: the screen state it leaves is exact
        /// and only its timing is not.
        /// </summary>
        public PresentationShadowEmit TryFade(
            bool nativeFadeIn,
            float? seconds,
            byte red,
            byte green,
            byte blue,
            byte alpha,
            float now,
            int recipients,
            out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(seconds ?? 0f, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryFade(epoch, id, sequence, FadeModeOf(nativeFadeIn), duration,
                             red, green, blue, alpha, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A camera flight to a world object, by its unique id, with the
        /// object id, tag and name as fallback addresses and the position as
        /// the last one. A fallback that cannot be carried is sent empty. No
        /// member is named: a flight to a player's avatar names its object.
        /// </summary>
        public PresentationShadowEmit TryCameraFlyTo(
            long targetUniqueId,
            string targetObjId,
            string targetCustomTag,
            string targetName,
            float x,
            float y,
            float z,
            float seconds,
            float now,
            int recipients,
            out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(seconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCameraFlyTo(epoch, id, sequence, targetUniqueId,
                             AsIdentifier(targetObjId), AsIdentifier(targetCustomTag), 0UL,
                             AsIdentifier(targetName), x, y, z, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        public PresentationShadowEmit TryCameraFlyBack(float seconds, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(seconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCameraFlyBack(epoch, id, sequence, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A cinematic flight to a world object, a member's avatar or a named
        /// scene object: exactly one of the three is the target. The duration
        /// is the one the node uses, which is the last non-zero input of
        /// <c>Flow_CameraCinematicFly</c> and 0.7 s at first. A node without a
        /// target flies back, which is a <see cref="PresentationCommandKind.CameraFlyBack"/>.
        /// </summary>
        public PresentationShadowEmit TryCameraCinematicFly(
            long targetUniqueId,
            string targetObjId,
            string targetCustomTag,
            ulong targetMemberId,
            string targetName,
            float x,
            float y,
            float z,
            float seconds,
            float now,
            int recipients,
            out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(seconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCameraCinematicFly(epoch, id, sequence, targetUniqueId,
                             AsIdentifier(targetObjId), AsIdentifier(targetCustomTag), targetMemberId,
                             AsIdentifier(targetName), x, y, z, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A timed cinematic: the camera eases to the target in one second,
        /// holds it for <paramref name="holdSeconds"/> and ends by itself. The
        /// target is a world object or a member's avatar, exactly one.
        /// </summary>
        public PresentationShadowEmit TryCameraCinematics(
            long targetUniqueId,
            string targetObjId,
            string targetCustomTag,
            ulong targetMemberId,
            float holdSeconds,
            float now,
            int recipients,
            out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            bool built = TryClampSeconds(holdSeconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCameraCinematics(epoch, id, sequence, targetUniqueId,
                             AsIdentifier(targetObjId), AsIdentifier(targetCustomTag), targetMemberId,
                             duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A camera shake with one of the game's presets. The preset asset holds
        /// the amplitude and the duration, so the command carries only its name;
        /// an empty or uncarriable name is withheld.
        /// </summary>
        public PresentationShadowEmit TryCameraShake(
            string presetName, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string name = AsIdentifier(presetName);
            bool built = name.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCameraShake(epoch, id, sequence, name, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A sound the game started by name, a sound group of its sound engine.
        /// Whether it loops is the flag of the variation that played, read from
        /// the native result: only a looping cue stays in the checkpoint, and a
        /// late peer is sent only that one. A name that is empty or cannot be
        /// carried is withheld.
        /// </summary>
        public PresentationShadowEmit TryAudioCue(
            string soundName, bool looping, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string name = AsIdentifier(soundName);
            bool built = name.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryAudioCue(epoch, id, sequence, name, looping, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// Every instance of a sound stopped: at once with a zero time, as the
        /// game's stop does, or faded out over the time it is given.
        /// </summary>
        public PresentationShadowEmit TryAudioStop(
            string soundName, float fadeSeconds, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            string name = AsIdentifier(soundName);
            bool built = name.Length > 0 &&
                         TryClampSeconds(fadeSeconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryAudioStop(epoch, id, sequence, name, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A sound group faded to a volume from zero to one over a time. The
        /// game refuses a volume outside that range and does nothing, so a
        /// volume that is outside it, or not a number, is withheld, not clamped.
        /// </summary>
        public PresentationShadowEmit TryAudioGroupVolume(
            string groupName, float volume, float fadeSeconds, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            string name = AsIdentifier(groupName);
            bool built = name.Length > 0 &&
                         TryClampSeconds(fadeSeconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryAudioGroupVolume(epoch, id, sequence, name, volume, duration,
                             out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>A playlist paused or unpaused by name; it stays paused until a command unpauses it.</summary>
        public PresentationShadowEmit TryPlaylistPause(
            string playlistName, bool paused, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string name = AsIdentifier(playlistName);
            bool built = name.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryPlaylistPause(epoch, id, sequence, name, paused, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// An override track pushed (on) or removed (off) by id. Off without an
        /// id is the game's stop-all form. The game would also push an empty id,
        /// but the model refuses that form, so it is withheld; and an id that
        /// cannot be carried is withheld too, never sent as the stop-all form.
        /// </summary>
        public PresentationShadowEmit TryMusicOverride(
            string trackName, bool on, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool named = !string.IsNullOrEmpty(trackName);
            string name = AsIdentifier(trackName);
            bool built = (!named || name.Length > 0) && (!on || named) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryMusicOverride(epoch, id, sequence, name, on, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The clip the ambient playlist plays, or no clip when the ambient is
        /// stopped. A clip name that cannot be carried is withheld, never sent
        /// as the stopped ambient.
        /// </summary>
        public PresentationShadowEmit TryAmbientPlay(
            string clipName, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool named = !string.IsNullOrEmpty(clipName);
            string name = AsIdentifier(clipName);
            bool built = (!named || name.Length > 0) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryAmbientPlay(epoch, id, sequence, name, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>The mixer transitioned to a named snapshot over a time.</summary>
        public PresentationShadowEmit TryAudioSnapshot(
            string snapshotName, float transitionSeconds, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            float duration;
            string name = AsIdentifier(snapshotName);
            bool built = name.Length > 0 &&
                         TryClampSeconds(transitionSeconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryAudioSnapshot(epoch, id, sequence, name, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A screen filter a node switched on or off: an "on" adds a layer of
        /// that filter and an "off" takes off its oldest layer, as the game's
        /// components stack. Every run of a node is sent, including an "off"
        /// of a filter with no layer: the game's "off" with nothing to destroy
        /// does nothing, and the checkpoint takes it the same way and keeps no
        /// debt for a later "on". A ninth layer of one filter is refused by the
        /// checkpoint, so it is withheld, and its later "off" still takes the
        /// oldest layer. A filter that is not listed is withheld.
        /// </summary>
        public PresentationShadowEmit TryFilter(
            PresentationFilterKind filter, bool on, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryFilterSet(epoch, id, sequence, filter, on, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The HUD object switched on or off by <c>Flow_HUDEnable</c>. The
        /// command carries the HUD as it is on screen, which also depends on
        /// the alpha (see <see cref="PresentationHudState"/>), and is sent only
        /// when that differs from what the presentation's checkpoint holds, so
        /// a switch that leaves the HUD hidden, or shown, sends nothing.
        /// </summary>
        public PresentationShadowEmit TryHudObject(bool active, float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null)
                return PresentationShadowEmit.None;

            hud = hud.WithObjectActive(active);
            return OfferHud(now, recipients, out frame);
        }

        /// <summary>
        /// The HUD alpha set to full or to nothing by <c>Flow_PlayerEnable</c>
        /// or <c>Flow_AffectCinematic</c>, at once or over a fade; the fade is
        /// the applier's. Sent as <see cref="TryHudObject"/> sends.
        /// </summary>
        public PresentationShadowEmit TryHudAlpha(bool shown, float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null)
                return PresentationShadowEmit.None;

            hud = hud.WithAlphaShown(shown);
            return OfferHud(now, recipients, out frame);
        }

        /// <summary>
        /// The combined HUD flag, when the checkpoint does not hold it yet. It
        /// compares with the checkpoint, not with the last flag computed, so a
        /// flag that was dropped or withheld is sent with the next change of
        /// either state instead of being lost.
        /// </summary>
        private PresentationShadowEmit OfferHud(float now, int recipients, out byte[] frame)
        {
            frame = null;
            bool hidden = hud.Hidden;
            bool held = checkpoint.GetSlotCommand(PresentationSlot.Hud) != null;
            if (hidden == held)
                return PresentationShadowEmit.None;

            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryHudVisibility(epoch, id, sequence, hidden, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The subtitle line, by the key the game localises: shown when the
        /// key is not empty, hidden when it is. A hide while no subtitle is
        /// shown changes nothing and is not sent.
        /// </summary>
        public PresentationShadowEmit TrySubtitle(string key, float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null)
                return PresentationShadowEmit.None;

            PresentationCommand command = null;
            bool built;
            if (string.IsNullOrEmpty(key))
            {
                if (checkpoint.GetSlotCommand(PresentationSlot.Subtitle) == null)
                    return PresentationShadowEmit.None;

                built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                        PresentationCommand.TrySubtitleHide(epoch, id, sequence, out command);
            }
            else
            {
                built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                        PresentationCommand.TrySubtitleShow(epoch, id, sequence, key, out command);
            }

            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The illustration slot: a named illustration shown, or hidden with an
        /// empty name, which it then holds until the next change. The time is
        /// the transition the game runs, which a late peer's replay leaves out.
        /// The game's panel passes an empty name on every open and close, so,
        /// as with the subtitle, a hide while no illustration is shown changes
        /// nothing and is not sent.
        /// </summary>
        public PresentationShadowEmit TryIllustrationShow(
            bool visible, string illustrationName, float seconds,
            float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null ||
                (!visible && checkpoint.GetSlotCommand(PresentationSlot.Illustration) == null))
            {
                return PresentationShadowEmit.None;
            }

            PresentationCommand command = null;
            float duration;
            string name = AsIdentifier(illustrationName);
            bool built = (!visible || name.Length > 0) &&
                         TryClampSeconds(seconds, out duration) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryIllustrationShow(epoch, id, sequence, visible,
                             name, duration, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The illustration panel's state, with or without its dark background,
        /// or closed. It carries no text: the panel's label is the subtitle
        /// slot's, and the game's open and close clear it and the illustration.
        /// </summary>
        public PresentationShadowEmit TryIllustrationPanel(
            PresentationPanelState state, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryIllustrationPanel(epoch, id, sequence, state, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A corner line: the voice whose blabber plays, the speaker sprite and
        /// the text key. An empty sprite is the game's own default.
        /// </summary>
        public PresentationShadowEmit TryCornerTalk(
            PresentationVoice voice, string speakerSprite, string text,
            float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = PresentationCommandPolicy.IsDefinedVoice(voice) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCornerTalk(epoch, id, sequence, voice,
                             AsIdentifier(speakerSprite), text, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The corner line hidden. The game hides the corner whether or not it
        /// shows a line, so, as with the subtitle, a hide while no corner line
        /// is shown changes nothing and is not sent.
        /// </summary>
        public PresentationShadowEmit TryCornerTalkHide(float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null || checkpoint.GetSlotCommand(PresentationSlot.CornerTalk) == null)
                return PresentationShadowEmit.None;

            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryCornerTalkHide(epoch, id, sequence, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The game's perspective text has started its sliding sequence. The
        /// command says only that it runs. It carries no text: the text is the
        /// window prefab's own label, no Flow node supplies one, and each
        /// machine localises it in its own language. It carries no speed or
        /// time either: the prefab sets the slide speed, and a Japanese, Chinese
        /// or Korean game slows it to a quarter. The game has no stop node;
        /// the window ends itself, which <see cref="TryPerspectiveTextEnd"/>
        /// sends.
        /// </summary>
        public PresentationShadowEmit TryPerspectiveText(float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryPerspectiveText(epoch, id, sequence, true, "", out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The perspective text's own end: its camera reached the end of the
        /// text, and the window starts its closing fade. It is the same kind
        /// with the flag clear and no text. As with the corner line and the
        /// tutorial window, the end is sent only while the checkpoint holds the
        /// text on, so one that nothing in this presentation started changes
        /// nothing and is not sent. It clears the slot, so a summary taken
        /// after the text ran is not given a finished text to replay.
        /// </summary>
        public PresentationShadowEmit TryPerspectiveTextEnd(float now, int recipients, out byte[] frame)
        {
            frame = null;
            if (checkpoint == null || checkpoint.GetSlotCommand(PresentationSlot.PerspectiveText) == null)
                return PresentationShadowEmit.None;

            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryPerspectiveText(epoch, id, sequence, false, "", out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A tutorial window the game opened, by the code of its id. An id
        /// outside <see cref="PresentationTutorialPolicy"/> is withheld, so a
        /// window the table does not know is never named. The window marks the
        /// local character taught, which an applier does for its own character
        /// only; the command names the window and nobody's record.
        /// </summary>
        public PresentationShadowEmit TryTutorial(ushort code, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = PresentationTutorialPolicy.TryToNative(code, out string _) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryTutorial(epoch, id, sequence, code, true, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The tutorial window closed. It names the window it closes, which the
        /// checkpoint holds, and the game closes its window whether or not this
        /// presentation opened it, so, as with the corner line, a close while no
        /// window of this presentation is shown changes nothing and is not sent.
        /// </summary>
        public PresentationShadowEmit TryTutorialHide(float now, int recipients, out byte[] frame)
        {
            frame = null;
            PresentationCommand shown = checkpoint == null
                ? null
                : checkpoint.GetSlotCommand(PresentationSlot.Tutorial);
            if (shown == null)
                return PresentationShadowEmit.None;

            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryTutorial(epoch, id, sequence, shown.Id, false, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// The native intro mode in the vocabulary's words: the node's "no
        /// words" input false is <see cref="PresentationIntroMode.Words"/> and
        /// true is <see cref="PresentationIntroMode.NoWords"/>.
        /// </summary>
        public static PresentationIntroMode IntroModeOf(bool noWords)
        {
            return noWords ? PresentationIntroMode.NoWords : PresentationIntroMode.Words;
        }

        /// <summary>
        /// The game's intro, played by <c>Flow_ShowIntro</c>, with or without
        /// its words. It is momentary: the game ends it by itself and nothing
        /// is held.
        /// </summary>
        public PresentationShadowEmit TryIntroPlay(PresentationIntroMode mode, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = PresentationCommandPolicy.IsDefinedIntroMode(mode) &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryIntroPlay(epoch, id, sequence, mode, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// Walk or run a non-participant actor (a world object, by its unique
        /// id) to a position. No member is named: a player's avatar is a
        /// later slice (decision P11), so a member target is never sent here.
        /// </summary>
        public PresentationShadowEmit TryActorWalkTo(
            long actorUniqueId, string objId, string customTag,
            float x, float y, float z, bool run, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorWalkTo(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, x, y, z, run, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>A non-participant actor turns to a direction (a world object, by unique id).</summary>
        public PresentationShadowEmit TryActorFacing(
            long actorUniqueId, string objId, string customTag,
            float x, float y, float z, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorFacing(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, x, y, z, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>A non-participant actor plays a named animation. An empty name is withheld.</summary>
        public PresentationShadowEmit TryActorAnimation(
            long actorUniqueId, string objId, string customTag, string animationName,
            float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string name = AsIdentifier(animationName);
            bool built = name.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorAnimation(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, name, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A non-participant actor picks up or puts down an item. The item may
        /// be empty when putting something down.
        /// </summary>
        public PresentationShadowEmit TryActorCarry(
            long actorUniqueId, string objId, string customTag, bool carrying, string itemName,
            float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorCarry(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, carrying,
                             AsIdentifier(itemName), out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>Where a non-participant actor is left when the scene lets go of it, and its pose.</summary>
        public PresentationShadowEmit TryActorFinalPose(
            long actorUniqueId, string objId, string customTag,
            float x, float y, float z, string poseName, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string pose = AsIdentifier(poseName);
            bool built = pose.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorFinalPose(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, x, y, z, pose, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>Sets one animator parameter of a non-participant actor.</summary>
        public PresentationShadowEmit TryActorAnimatorParam(
            long actorUniqueId, string objId, string customTag, string parameterName,
            PresentationAnimatorParamType type, float value, float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            string name = AsIdentifier(parameterName);
            bool built = name.Length > 0 &&
                         TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryActorAnimatorParam(epoch, id, sequence, actorUniqueId,
                             AsIdentifier(objId), AsIdentifier(customTag), 0UL, name, type, value, out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// A floating text bubble at a world position, in one of the game's
        /// colours (the donation box's money text). The text is withheld when
        /// it cannot be carried.
        /// </summary>
        public PresentationShadowEmit TryEffectBubble(
            PresentationBubbleColor color, float x, float y, float z, string text,
            float now, int recipients, out byte[] frame)
        {
            PresentationCommand command = null;
            bool built = TryNext(out ulong epoch, out uint id, out uint sequence) &&
                         PresentationCommand.TryEffectBubble(epoch, id, sequence, color, 0UL,
                             x, y, z, text ?? "", out command);
            return Offer(command, built, now, recipients, out frame);
        }

        /// <summary>
        /// End the open presentation with its cause and hand back its account.
        /// The end is never refused by a cap, and its sends, one per member of
        /// <paramref name="recipients"/>, are charged to the per-second budget.
        /// A cause that is not defined ends it as failed. The presentation is
        /// closed here even when no frame could be made, which only an
        /// exhausted sequence causes.
        /// </summary>
        public PresentationShadowEmit TryEnd(
            PresentationEndCause cause,
            float now,
            int recipients,
            out byte[] frame,
            out PresentationShadowEmission summary)
        {
            frame = null;
            summary = default(PresentationShadowEmission);
            if (checkpoint == null)
                return PresentationShadowEmit.None;

            ushort code = PresentationEndCauses.ToCode(cause);
            if (code == 0)
                code = PresentationEndCauses.ToCode(PresentationEndCause.Failed);

            PresentationCommand end;
            byte[] built;
            if (TryNext(out ulong epoch, out uint id, out uint sequence) &&
                PresentationCommand.TrySessionEnd(epoch, id, sequence, code, out end) &&
                PresentationCommandCodec.TryEncode(end, out built) &&
                checkpoint.Apply(checkpoint.OwnerSteamId, end) == PresentationApply.Applied)
            {
                PresentationShadowReceiver.Bump(ref frames);
                Charge(now, SendCost(recipients));
                frame = built;
            }
            else
            {
                PresentationShadowReceiver.Bump(ref withheld);
            }

            summary = Summarize(frame != null ? code : (ushort)0);
            Close();
            return frame != null ? PresentationShadowEmit.Frame : PresentationShadowEmit.Withheld;
        }

        /// <summary>
        /// Drop the open presentation without an end, at a session boundary,
        /// where receivers drop theirs too. True with its account when one was
        /// open. The id counter is kept, so an id is not reused in its epoch.
        /// </summary>
        public bool Reset(out PresentationShadowEmission summary)
        {
            summary = default(PresentationShadowEmission);
            if (checkpoint == null)
                return false;

            summary = Summarize(0);
            Close();
            return true;
        }

        /// <summary>
        /// Count a frame of the open presentation that the transport could not
        /// hand to every member. A receiver that missed it sees a gap.
        /// </summary>
        public void NoteUnsent()
        {
            if (checkpoint != null)
                PresentationShadowReceiver.Bump(ref unsent);
        }

        /// <summary>Whether the open presentation holds a value in a single-value slot.</summary>
        public bool Holds(PresentationSlot slot)
        {
            return checkpoint != null && checkpoint.GetSlotCommand(slot) != null;
        }

        /// <summary>The summary commands of the open presentation, as its checkpoint writes them.</summary>
        public bool TrySummarize(PresentationCommand[] buffer, out int count)
        {
            count = 0;
            return checkpoint != null && checkpoint.TrySummarize(buffer, out count);
        }

        /// <summary>
        /// The header of the next command of the open presentation. False when
        /// none is open or its sequence is exhausted.
        /// </summary>
        private bool TryNext(out ulong epoch, out uint id, out uint sequence)
        {
            epoch = 0UL;
            id = 0U;
            sequence = 0U;
            if (checkpoint == null || checkpoint.SequenceFloor == uint.MaxValue)
                return false;

            epoch = checkpoint.SessionEpoch;
            id = checkpoint.PresentationId;
            sequence = checkpoint.SequenceFloor + 1U;
            return true;
        }

        /// <summary>
        /// The caps are asked first and counted last, so a command that is
        /// refused uses no budget, and the checkpoint takes the command only
        /// after its frame exists, so the checkpoint never holds a command
        /// that was not sent.
        /// </summary>
        private PresentationShadowEmit Offer(
            PresentationCommand command,
            bool built,
            float now,
            int recipients,
            out byte[] frame)
        {
            frame = null;
            if (checkpoint == null)
                return PresentationShadowEmit.None;

            byte[] encoded = null;
            if (!built || command == null || !PresentationCommandCodec.TryEncode(command, out encoded))
            {
                PresentationShadowReceiver.Bump(ref withheld);
                return PresentationShadowEmit.Withheld;
            }

            int cost = SendCost(recipients);
            if (commands >= MaximumCommandsPerPresentation || !HasSendRoom(now, cost))
            {
                PresentationShadowReceiver.Bump(ref overCap);
                return PresentationShadowEmit.OverCap;
            }

            if (checkpoint.Apply(checkpoint.OwnerSteamId, command) != PresentationApply.Applied)
            {
                PresentationShadowReceiver.Bump(ref withheld);
                return PresentationShadowEmit.Withheld;
            }

            commands++;
            PresentationShadowReceiver.Bump(ref frames);
            Charge(now, cost);
            frame = encoded;
            return PresentationShadowEmit.Frame;
        }

        /// <summary>
        /// The sends a frame costs: one per member it goes to, and one when it
        /// goes to nobody, so the emitter's own pace is bounded too.
        /// </summary>
        private static int SendCost(int recipients)
        {
            return recipients < 1 ? 1 : recipients;
        }

        /// <summary>
        /// Whether a command costing <paramref name="cost"/> sends fits in the
        /// second up to now with room left for the presentation's end, which
        /// costs as much. A time that is not a number admits nothing.
        /// </summary>
        private bool HasSendRoom(float now, int cost)
        {
            if (float.IsNaN(now) || float.IsInfinity(now))
                return false;

            return (long)SendsWithin(now) + cost + cost <= MaximumSendsPerSecond;
        }

        /// <summary>
        /// The sends of the frames handed out in the second up to now. A frame
        /// stamped after now, as when the clock stepped back, has expired.
        /// </summary>
        private int SendsWithin(float now)
        {
            long sends = 0;
            for (int slot = 0; slot < RememberedFrames; slot++)
            {
                float at = sentAt[slot];
                if (sentCost[slot] > 0 && at <= now && now - at < SendWindowSeconds)
                    sends += sentCost[slot];
            }

            return sends > int.MaxValue ? int.MaxValue : (int)sends;
        }

        /// <summary>
        /// Charge a frame handed out now to the send window, and note the
        /// busiest second of the open presentation. A frame handed out at a
        /// time that is not a number cannot be placed in a second.
        /// </summary>
        private void Charge(float now, int cost)
        {
            if (float.IsNaN(now) || float.IsInfinity(now))
                return;

            sentAt[nextSent] = now;
            sentCost[nextSent] = cost;
            nextSent = (nextSent + 1) % RememberedFrames;
            int sends = SendsWithin(now);
            if (sends > peakSends)
                peakSends = sends;
        }

        private PresentationShadowEmission Summarize(ushort endCauseCode)
        {
            return new PresentationShadowEmission(
                checkpoint.PresentationId,
                scriptName,
                endCauseCode,
                checkpoint.SequenceFloor,
                frames,
                withheld,
                overCap,
                unsent,
                reportedSkippedOpenings,
                peakSends);
        }

        private void Close()
        {
            checkpoint = null;
            hud = PresentationHudState.Initial;
            scriptName = null;
            commands = 0;
            frames = 0;
            withheld = 0;
            overCap = 0;
            unsent = 0;
            reportedSkippedOpenings = 0;
            peakSends = 0;
        }
    }
}
