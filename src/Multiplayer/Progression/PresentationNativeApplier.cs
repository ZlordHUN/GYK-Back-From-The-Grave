using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a fade call on the screen came to.</summary>
    public enum PresentationNativeStep : byte
    {
        None = 0,

        /// <summary>The game took the call and started the fade.</summary>
        Done = 1,

        /// <summary>
        /// The game would not take it: a transition of the game's own is playing, or it has no
        /// transition component. Nothing was made and the screen is as it was.
        /// </summary>
        Declined = 2,

        /// <summary>
        /// The game is busy with the transition this screen started itself. The screen keeps the
        /// call and makes it when that transition ends, so the caller has nothing left to retry.
        /// Only a reveal waits; a cover is declined.
        /// </summary>
        Deferred = 3
    }

    /// <summary>
    /// The machine's screen as the first native applier writes it: the letterbox and the fade. The
    /// shipped sink calls the game's camera tools inside a scope that keeps the lane's own hooks
    /// quiet; a test records. A call may throw; the applier counts it and never lets it reach the
    /// caller.
    /// </summary>
    public interface IPresentationNativeScreen
    {
        /// <summary>Show or hide the letterbox the way the game's own tween does. True when it was made.</summary>
        bool SetLetterbox(bool show);

        /// <summary>
        /// Cover the screen with the colour (<paramref name="cover"/>) or reveal it from that colour.
        /// A time of zero or less leaves the transition to the game's own setting.
        /// </summary>
        PresentationNativeStep PlayFade(bool cover, float seconds, byte red, byte green, byte blue, byte alpha);

        /// <summary>Hide a letterbox this applier showed and nothing since took over.</summary>
        bool RestoreLetterbox();

        /// <summary>Reveal a screen this applier covered and nothing since took over.</summary>
        PresentationNativeStep RestoreFade(float seconds, byte red, byte green, byte blue, byte alpha);

        /// <summary>
        /// How many times this player's own game wrote the letterbox, not counting this screen's own
        /// writes. A change since a presentation wrote it means the screen is no longer that presentation's.
        /// </summary>
        int LocalLetterboxWrites { get; }

        /// <summary>The same count for the fade.</summary>
        int LocalFadeWrites { get; }
    }

    /// <summary>What <see cref="PresentationNativeApplier.Apply"/> did with one permitted command.</summary>
    public enum PresentationNativeOutcome : byte
    {
        None = 0,

        /// <summary>The game took the command.</summary>
        Applied = 1,

        /// <summary>
        /// The command names no live presentation of this applier: it ended, another presentation or
        /// epoch is named, or the owner is not set.
        /// </summary>
        NotCurrent = 2,

        /// <summary>The kind, or the fade mode, is not one this applier writes. Counted, never applied.</summary>
        NotImplemented = 3,

        /// <summary>The owner's scene is not the one selected and joined on this machine, so nothing was written.</summary>
        NotSelected = 4,

        /// <summary>
        /// A reveal or a letterbox off for a screen this presentation never covered, or no longer holds
        /// (another presentation or this player's own game took it).
        /// </summary>
        NothingToUndo = 5,

        /// <summary>
        /// The game declined the call. A cover or a letterbox is taken back; for a reveal the screen is
        /// the game's own flow's now, so the presentation lets go of it.
        /// </summary>
        Refused = 6,

        /// <summary>The sink or the scene seam threw.</summary>
        Failed = 7,

        /// <summary>The reveal waits for the transition this screen started, and the screen runs it then.</summary>
        Deferred = 8
    }

    /// <summary>
    /// What one presentation has put on this machine's screen and not yet taken off: the one thing the
    /// restore reads, so it removes only what this presentation added. It holds no identity of a peer:
    /// the receiver keeps it beside the presentation's record, makes it with the record and lets it go
    /// with it, and the applier closes it at the restore, once.
    /// </summary>
    public sealed class PresentationNativeApplied
    {
        internal PresentationNativeApplied(ulong sessionEpoch, uint presentationId, string scriptName)
        {
            SessionEpoch = sessionEpoch;
            PresentationId = presentationId;
            ScriptName = scriptName ?? "";
            IsLive = true;
        }

        public ulong SessionEpoch { get; }
        public uint PresentationId { get; }
        public string ScriptName { get; }

        /// <summary>False once the restore ran: nothing more is written for this presentation.</summary>
        public bool IsLive { get; internal set; }

        /// <summary>This presentation showed the letterbox and has not hidden it, and nothing took it over.</summary>
        public bool LetterboxShown { get; internal set; }

        /// <summary>This presentation covered the screen and has not revealed it, and nothing took it over.</summary>
        public bool FadeCovered { get; internal set; }

        internal byte CoverRed;
        internal byte CoverGreen;
        internal byte CoverBlue;
        internal byte CoverAlpha;

        // The screen's count of this player's own writes when this presentation wrote the letterbox and
        // the fade: a later count means this player's own game took the screen after it.
        internal int LetterboxLocalMark;
        internal int FadeLocalMark;
    }

    /// <summary>
    /// The first native applier: it writes the letterbox and the fade of a presentation whose catalog
    /// switch is on, and restores them when the presentation ends, and nothing else.
    ///
    /// <list type="bullet">
    /// <item>It is asked about one command the checkpoint took and the policy permitted, after the
    /// receiver recorded the command's restore. It writes a letterbox or a cover only while the
    /// owner's scene is the one selected and joined on this machine (<c>isSelectedScene</c>), asked
    /// immediately before the write and checked again after the question, since the answer can run
    /// game code that ends the presentation. Another owner's scene, a scene this player did not join,
    /// no scene, and a machine that plays a local cutscene of its own get nothing, so a distant
    /// player's screen is never covered.</item>
    /// <item>An undo (a reveal, a letterbox off) only takes off what this presentation itself put on
    /// and still holds, so it does not ask for the scene: a scene that stopped answering must not
    /// leave a cover on the screen. For the same reason the restore never asks.</item>
    /// <item>A kind it does not write is counted and left alone. A fade mode that covers and reveals
    /// inside one command is not written either: the shipped emitter sends none, and a callback that
    /// outlived the presentation would write after its end.</item>
    /// <item>What it writes is recorded in the presentation's <see cref="PresentationNativeApplied"/>
    /// before the call, so a release that runs inside the call still sees it and takes it off. A call
    /// the game declines is taken back; a call that throws is kept as written, because a restore of
    /// nothing is harmless and a screen left covered is not.</item>
    /// <item>The game declines a fade while a transition plays. When that transition is the screen's
    /// own (a cover still running), the screen keeps the reveal and makes it when the cover ends, so
    /// an owner who leaves mid-cover cannot leave the screen black. When it is the game's own flow,
    /// the screen is that flow's: the presentation lets go of it.</item>
    /// <item>The screen is one physical thing: a presentation that writes the letterbox or the fade takes
    /// it over from the one before, whose restore then leaves it alone, and so does this player's own
    /// game (<see cref="IPresentationNativeScreen.LocalLetterboxWrites"/>), so a restore never takes off
    /// what something else put on.</item>
    /// <item>The restore runs once, by the cleanup ledger's first end.</item>
    /// <item>No exception leaves it.</item>
    /// </list>
    /// </summary>
    public sealed class PresentationNativeApplier
    {
        /// <summary>The number of outcomes, for a count per outcome.</summary>
        public const int OutcomeCount = 9;

        /// <summary>The time a restore reveals a covered screen in.</summary>
        public const float RestoreFadeSeconds = 0.5f;

        /// <summary>The lines this applier writes to its log in all: the rest are only counted.</summary>
        public const int MaximumLogLines = 32;

        private readonly IPresentationNativeScreen screen;
        private readonly Func<ulong, string, bool> isSelectedScene;
        private readonly Action<string> log;
        private readonly int[] outcomes = new int[OutcomeCount];
        private int letterboxRestores;
        private int fadeRestores;
        private int deferredRestores;
        private int restoreFailures;
        private int localTakeovers;
        private int logged;

        // The presentation whose letterbox, and whose cover, is on the screen now.
        private PresentationNativeApplied letterboxHolder;
        private PresentationNativeApplied fadeHolder;

        /// <param name="screen">The screen to write.</param>
        /// <param name="isSelectedScene">
        /// True when the scene of this owner (the authenticated sender) and script is the one selected
        /// and joined on this machine and no local presentation holds the screen.
        /// </param>
        /// <param name="log">Where the bounded lines go, or null for none.</param>
        public PresentationNativeApplier(
            IPresentationNativeScreen screen,
            Func<ulong, string, bool> isSelectedScene,
            Action<string> log)
        {
            this.screen = screen ?? throw new ArgumentNullException(nameof(screen));
            this.isSelectedScene = isSelectedScene ?? throw new ArgumentNullException(nameof(isSelectedScene));
            this.log = log;
        }

        /// <summary>The count of commands that ended in one outcome, since this applier was made.</summary>
        public int OutcomeCountOf(PresentationNativeOutcome outcome)
        {
            int index = (int)outcome;
            return index < 0 || index >= outcomes.Length ? 0 : outcomes[index];
        }

        /// <summary>Letterboxes taken off by a restore.</summary>
        public int LetterboxRestores { get { return letterboxRestores; } }

        /// <summary>Covers revealed by a restore.</summary>
        public int FadeRestores { get { return fadeRestores; } }

        /// <summary>Reveals a restore handed to the screen to make when its own transition ends.</summary>
        public int DeferredRestores { get { return deferredRestores; } }

        /// <summary>Restores the game declined or that threw. Each presentation still settled.</summary>
        public int RestoreFailures { get { return restoreFailures; } }

        /// <summary>Restores skipped because this player's own game wrote the screen after the presentation.</summary>
        public int LocalTakeovers { get { return localTakeovers; } }

        /// <summary>Starts the record of what one presentation writes; the receiver makes it with the presentation.</summary>
        public PresentationNativeApplied Begin(ulong sessionEpoch, uint presentationId, string scriptName)
        {
            return new PresentationNativeApplied(sessionEpoch, presentationId, scriptName);
        }

        /// <summary>
        /// Write one permitted command, for the presentation <paramref name="state"/> of the authenticated
        /// owner. Never throws.
        /// </summary>
        public PresentationNativeOutcome Apply(
            ulong ownerSteamId,
            PresentationNativeApplied state,
            PresentationCommand command)
        {
            PresentationNativeOutcome outcome;
            try
            {
                outcome = ApplyCore(ownerSteamId, state, command);
            }
            catch (Exception ex)
            {
                Note("a command failed: " + ex.GetType().Name);
                outcome = PresentationNativeOutcome.Failed;
            }

            int index = (int)outcome;
            if (index >= 0 && index < outcomes.Length && outcomes[index] < int.MaxValue)
                outcomes[index]++;
            return outcome;
        }

        // What this presentation still holds of the one screen: it wrote it, nothing newer took it over
        // and this player's own game did not write it since.
        private bool HoldsLetterbox(PresentationNativeApplied state)
        {
            return state.LetterboxShown && ReferenceEquals(letterboxHolder, state) &&
                   screen.LocalLetterboxWrites == state.LetterboxLocalMark;
        }

        private bool HoldsFade(PresentationNativeApplied state)
        {
            return state.FadeCovered && ReferenceEquals(fadeHolder, state) &&
                   screen.LocalFadeWrites == state.FadeLocalMark;
        }

        private void LetGoOfLetterbox(PresentationNativeApplied state)
        {
            state.LetterboxShown = false;
            if (ReferenceEquals(letterboxHolder, state))
                letterboxHolder = null;
        }

        private void LetGoOfFade(PresentationNativeApplied state)
        {
            state.FadeCovered = false;
            if (ReferenceEquals(fadeHolder, state))
                fadeHolder = null;
        }

        private PresentationNativeOutcome ApplyCore(
            ulong ownerSteamId,
            PresentationNativeApplied state,
            PresentationCommand command)
        {
            if (ownerSteamId == 0UL || state == null || !state.IsLive || command == null)
                return PresentationNativeOutcome.NotCurrent;

            PresentationCommandHeader header = command.Header;
            if (header.PresentationId != state.PresentationId || header.SessionEpoch != state.SessionEpoch)
                return PresentationNativeOutcome.NotCurrent;

            PresentationCommandKind kind = command.Kind;
            bool letterbox = kind == PresentationCommandKind.Letterbox;
            bool fade = kind == PresentationCommandKind.Fade;
            PresentationFadeMode mode = command.FadeMode;
            if ((!letterbox && !fade) ||
                (fade && mode != PresentationFadeMode.Cover && mode != PresentationFadeMode.Reveal))
            {
                return PresentationNativeOutcome.NotImplemented;
            }

            // An undo takes off what this presentation put on and still holds. It does not ask for the
            // scene: a scene that stopped answering (it timed out, the legacy lane ended it, a mirror
            // began) must not leave the bars or a cover on the screen. On a screen it does not hold,
            // it writes nothing: a reveal would play a transition from a colour nobody showed, and a
            // letterbox off would hide another presentation's bars.
            bool reveal = fade && mode == PresentationFadeMode.Reveal;
            bool hide = letterbox && !command.Flag;
            if (reveal || hide)
            {
                if (reveal ? !HoldsFade(state) : !HoldsLetterbox(state))
                {
                    NoteTakenOver(state, reveal);
                    return PresentationNativeOutcome.NothingToUndo;
                }

                return reveal ? ApplyReveal(state, command) : ApplyLetterboxOff(state);
            }

            // The question can run game code, so the presentation is checked again after it.
            if (!isSelectedScene(ownerSteamId, state.ScriptName))
                return PresentationNativeOutcome.NotSelected;
            if (!state.IsLive)
                return PresentationNativeOutcome.NotCurrent;

            return letterbox ? ApplyLetterboxOn(state) : ApplyCover(state, command);
        }

        // A presentation that is told to undo what it no longer holds lets go of the claim, so its end
        // does not take off what is another's now.
        private void NoteTakenOver(PresentationNativeApplied state, bool fade)
        {
            if (fade)
            {
                if (state.FadeCovered)
                {
                    Bump(ref localTakeovers);
                    LetGoOfFade(state);
                }
            }
            else if (state.LetterboxShown)
            {
                Bump(ref localTakeovers);
                LetGoOfLetterbox(state);
            }
        }

        private PresentationNativeOutcome ApplyLetterboxOn(PresentationNativeApplied state)
        {
            PresentationNativeApplied previousHolder = letterboxHolder;
            bool previousHolderShown = previousHolder != null && previousHolder.LetterboxShown;
            bool before = state.LetterboxShown;
            int previousMark = state.LetterboxLocalMark;

            // Written down before the call: a release inside it must still find it and take it off.
            if (previousHolder != null && !ReferenceEquals(previousHolder, state))
                previousHolder.LetterboxShown = false;
            letterboxHolder = state;
            state.LetterboxShown = true;
            state.LetterboxLocalMark = screen.LocalLetterboxWrites;

            bool took;
            try
            {
                took = screen.SetLetterbox(true);
            }
            catch (Exception ex)
            {
                Note("the letterbox call failed: " + ex.GetType().Name);
                return PresentationNativeOutcome.Failed;
            }

            if (!took)
            {
                if (state.IsLive)
                {
                    state.LetterboxShown = before;
                    state.LetterboxLocalMark = previousMark;
                    letterboxHolder = previousHolder;
                    if (previousHolder != null && !ReferenceEquals(previousHolder, state) && previousHolder.IsLive)
                        previousHolder.LetterboxShown = previousHolderShown;
                }

                Note("the game declined the letterbox");
                return PresentationNativeOutcome.Refused;
            }

            Note("applied letterbox on of presentation " + state.PresentationId +
                 " '" + PresentationShadowText.Printable(state.ScriptName) + "'");
            return PresentationNativeOutcome.Applied;
        }

        private PresentationNativeOutcome ApplyLetterboxOff(PresentationNativeApplied state)
        {
            bool took;
            try
            {
                took = screen.SetLetterbox(false);
            }
            catch (Exception ex)
            {
                Note("the letterbox call failed: " + ex.GetType().Name);
                return PresentationNativeOutcome.Failed;
            }

            if (!took)
            {
                Note("the game declined the letterbox");
                return PresentationNativeOutcome.Refused;
            }

            if (state.IsLive)
                LetGoOfLetterbox(state);

            Note("applied letterbox off of presentation " + state.PresentationId +
                 " '" + PresentationShadowText.Printable(state.ScriptName) + "'");
            return PresentationNativeOutcome.Applied;
        }

        private PresentationNativeOutcome ApplyCover(PresentationNativeApplied state, PresentationCommand command)
        {
            PresentationNativeApplied previousHolder = fadeHolder;
            bool previousHolderCovered = previousHolder != null && previousHolder.FadeCovered;
            bool before = state.FadeCovered;
            int previousMark = state.FadeLocalMark;

            if (previousHolder != null && !ReferenceEquals(previousHolder, state))
                previousHolder.FadeCovered = false;
            fadeHolder = state;
            state.FadeCovered = true;
            state.FadeLocalMark = screen.LocalFadeWrites;
            state.CoverRed = command.Red;
            state.CoverGreen = command.Green;
            state.CoverBlue = command.Blue;
            state.CoverAlpha = command.Alpha;

            PresentationNativeStep step;
            try
            {
                step = screen.PlayFade(true, command.Duration, command.Red, command.Green, command.Blue, command.Alpha);
            }
            catch (Exception ex)
            {
                Note("the fade call failed: " + ex.GetType().Name);
                return PresentationNativeOutcome.Failed;
            }

            // A cover is made now or not at all: a deferred one is taken back like a declined one.
            if (step != PresentationNativeStep.Done)
            {
                if (state.IsLive)
                {
                    state.FadeCovered = before;
                    state.FadeLocalMark = previousMark;
                    fadeHolder = previousHolder;
                    if (previousHolder != null && !ReferenceEquals(previousHolder, state) && previousHolder.IsLive)
                        previousHolder.FadeCovered = previousHolderCovered;
                }

                Note("the game declined the fade");
                return PresentationNativeOutcome.Refused;
            }

            Note("applied fade cover of presentation " + state.PresentationId +
                 " '" + PresentationShadowText.Printable(state.ScriptName) + "'");
            return PresentationNativeOutcome.Applied;
        }

        private PresentationNativeOutcome ApplyReveal(PresentationNativeApplied state, PresentationCommand command)
        {
            // A reveal comes out of the colour the cover went in.
            PresentationNativeStep step;
            try
            {
                step = screen.PlayFade(false, command.Duration, state.CoverRed, state.CoverGreen, state.CoverBlue,
                    state.CoverAlpha);
            }
            catch (Exception ex)
            {
                Note("the fade call failed: " + ex.GetType().Name);
                return PresentationNativeOutcome.Failed;
            }

            // Done, or handed to the screen to make when its own cover ends: either way it is no longer
            // this presentation's to undo. Declined means the game's own flow plays a transition: the
            // screen is that flow's, so the claim goes with it and the end will not touch it.
            if (state.IsLive)
                LetGoOfFade(state);

            string name = " of presentation " + state.PresentationId +
                          " '" + PresentationShadowText.Printable(state.ScriptName) + "'";
            if (step == PresentationNativeStep.Done)
            {
                Note("applied fade reveal" + name);
                return PresentationNativeOutcome.Applied;
            }

            if (step == PresentationNativeStep.Deferred)
            {
                Note("the fade reveal waits for the running cover" + name);
                return PresentationNativeOutcome.Deferred;
            }

            Note("the game declined the fade reveal" + name);
            return PresentationNativeOutcome.Refused;
        }

        /// <summary>
        /// Take off what the presentation put on and closes it: nothing more is written for it. The
        /// receiver calls this from the cleanup ledger's first end, so it runs once however many causes
        /// meet. It does not ask for the scene. A reveal the game cannot make yet because the screen's
        /// own cover is still running is kept by the screen and made when that cover ends. Returns the
        /// number of restores it ran. Never throws.
        /// </summary>
        public int Restore(PresentationNativeApplied state)
        {
            if (state == null || !state.IsLive)
                return 0;

            // What this presentation still holds of the one screen; a newer presentation, or this
            // player's own game, took the rest.
            bool letterbox = HoldsLetterbox(state);
            bool covered = HoldsFade(state);
            if (state.LetterboxShown && !letterbox)
                Bump(ref localTakeovers);
            if (state.FadeCovered && !covered)
                Bump(ref localTakeovers);
            byte red = state.CoverRed;
            byte green = state.CoverGreen;
            byte blue = state.CoverBlue;
            byte alpha = state.CoverAlpha;

            // Closed before the first call: a call that re-enters finds nothing left to write or take off.
            state.IsLive = false;
            LetGoOfLetterbox(state);
            LetGoOfFade(state);

            int ran = 0;
            if (letterbox)
            {
                ran++;
                try
                {
                    if (screen.RestoreLetterbox())
                        Bump(ref letterboxRestores);
                    else
                        RestoreDeclined("letterbox");
                }
                catch (Exception ex)
                {
                    RestoreThrew("letterbox", ex);
                }
            }

            if (covered)
            {
                ran++;
                try
                {
                    PresentationNativeStep step = screen.RestoreFade(RestoreFadeSeconds, red, green, blue, alpha);
                    if (step == PresentationNativeStep.Done)
                        Bump(ref fadeRestores);
                    else if (step == PresentationNativeStep.Deferred)
                        Bump(ref deferredRestores);
                    else
                        RestoreDeclined("fade");
                }
                catch (Exception ex)
                {
                    RestoreThrew("fade", ex);
                }
            }

            if (ran != 0)
            {
                Note("restored " + (letterbox ? "the letterbox" : "") + (letterbox && covered ? " and " : "") +
                     (covered ? "the fade" : "") + " of presentation " + state.PresentationId +
                     " '" + PresentationShadowText.Printable(state.ScriptName) + "'");
            }

            return ran;
        }

        private void RestoreDeclined(string what)
        {
            Bump(ref restoreFailures);
            Note("the game declined to restore the " + what);
        }

        private void RestoreThrew(string what, Exception ex)
        {
            Bump(ref restoreFailures);
            Note("the " + what + " restore failed: " + ex.GetType().Name);
        }

        private static void Bump(ref int counter)
        {
            if (counter < int.MaxValue)
                counter++;
        }

        // One bounded line at a time, and never a fault of its own: a log that throws must not stop
        // a restore, since the ledger settles after it.
        private void Note(string line)
        {
            if (log == null || logged >= MaximumLogLines)
                return;

            logged++;
            try
            {
                log("[PresentationNative] " + line);
            }
            catch (Exception)
            {
            }
        }
    }
}
