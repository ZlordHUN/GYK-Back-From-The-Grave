using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The Flow nodes whose own work the shadow lane watches. A node's handler
    /// arms the handler scope with its identity while it does that work, and
    /// the hooks on the game's native methods, which are global, look at the
    /// scope before they send anything. The numbers are stable: the audio
    /// nodes come first, then the screen filters, then the HUD.
    /// </summary>
    public enum PresentationScopedNode : byte
    {
        None = 0,
        PlaySound = 1,
        StopSound = 2,
        FadeSoundToVolume = 3,
        PausePlaylist = 4,
        OvrMusic = 5,
        PlayAmbient = 6,
        TransitionToSnapshot = 7,

        /// <summary>
        /// Its override music and its HUD alpha. Its letterbox has its own
        /// hook, and its control, bubbles and overhead panel stay personal.
        /// </summary>
        PlayerEnable = 8,

        /// <summary>Only the boulder sound it plays unless muted: the shake has its own hook.</summary>
        CameraShake = 9,

        /// <summary>Only the coin sound: the money bubble is another kind.</summary>
        DonateToBox = 10,

        /// <summary>The VCR and glitch filter, added or removed by its "Remove filter?" input.</summary>
        CameraFilterVcrGlitch = 11,

        /// <summary>The TV wide-screen filter, added or removed by its "Remove filter?" input.</summary>
        CameraFilterTvWideScreen = 12,

        /// <summary>The scene-in-the-past filter, added or removed by its "Remove filter?" input.</summary>
        AddCameraFilterSceneInThePast = 13,

        /// <summary>The HUD object's active flag.</summary>
        HudEnable = 14,

        /// <summary>Only the HUD alpha it re-asserts: its letterbox has its own hook.</summary>
        AffectCinematic = 15,

        /// <summary>
        /// Flow_TeleportToWGO: the teleport of the player whose character it moves. Its call is the native
        /// teleport with the fade, which the scene-teleport hook observes (decisions 87-88).
        /// </summary>
        TeleportWithFade = 16
    }

    /// <summary>
    /// What a hook observes while a node's handler runs: a native method the
    /// node's own work reaches, or the node's own read of its input.
    /// </summary>
    public enum PresentationScopedCall : byte
    {
        None = 0,
        PlaySound = 1,
        StopAllOfSound = 2,
        FadeOutAllOfSound = 3,
        FadeSoundGroupToVolume = 4,
        PausePlaylist = 5,
        UnpausePlaylist = 6,
        StopPlaylist = 7,
        TriggerPlaylistClip = 8,
        PlayOvrMusic = 9,
        StopOvrMusic = 10,
        TransitionToSnapshot = 11,

        /// <summary>
        /// The node's own read of its "Remove filter?" input. A filter node
        /// adds or removes its components after that one read, so the read is
        /// what says which of the two it does; the scope records it and the
        /// node's first output call reports it.
        /// </summary>
        ReadFilterRemove = 12,

        /// <summary>The HUD object switched on or off.</summary>
        EnableHud = 13,

        /// <summary>The HUD alpha set, at once or over a short fade.</summary>
        ChangeHudAlpha = 14,

        /// <summary>The floating money text the donation box node shows at the box.</summary>
        ShowBubble = 15,

        /// <summary>The native teleport with the fade, from the teleport node (decision 87-88).</summary>
        TeleportWithFade = 16
    }

    /// <summary>
    /// A node's own work, ended: which node it was and what the scope recorded
    /// of its input. It exists only for a node that was armed, so a caller that
    /// holds one knows the work was a node's own.
    /// </summary>
    public readonly struct PresentationScopeEnd
    {
        /// <summary>The node that was armed; <see cref="PresentationScopedNode.None"/> when none was.</summary>
        public readonly PresentationScopedNode Node;

        /// <summary>Whether the node read its watched input while it was armed.</summary>
        public readonly bool InputObserved;

        /// <summary>The value the node read from its watched input; false when it read none.</summary>
        public readonly bool Input;

        internal PresentationScopeEnd(PresentationScopedNode node, bool inputObserved, bool input)
        {
            Node = node;
            InputObserved = inputObserved;
            Input = inputObserved && input;
        }
    }

    /// <summary>
    /// Which Flow node is doing its own work on this thread, if any. The game's
    /// native methods are global, so a hook on one that is gated only on an
    /// open presentation sends every interface click, tool sound, world loop,
    /// zone track and HUD change of a fishing window while the cutscene lasts.
    /// A hook that asks this scope sends only what a watched node makes.
    ///
    /// <list type="bullet">
    /// <item>A node's handler <see cref="Arm(PresentationScopedNode, object)"/>s
    /// the scope with its identity, and its finalizer
    /// <see cref="PutBack"/>s what was there before, so a handler that runs
    /// inside another handler's work puts the outer node back when it is
    /// done.</item>
    /// <item>A node's own work is done once it calls an output, and everything
    /// after belongs to the nodes downstream, so every output call
    /// <see cref="End"/>s the scope. A native call is observed only while the
    /// scope is armed by a node whose allowed calls (see
    /// <see cref="Allows(PresentationScopedNode, PresentationScopedCall)"/>)
    /// include it.</item>
    /// <item>A node that decides what it does by reading an input is armed with
    /// that input's port. The hook on the read reports every read to
    /// <see cref="ObserveInput"/>, which records the node's own read, by the
    /// port's identity and never by evaluating anything, and
    /// <see cref="End"/> hands the record on, so the command can be sent after
    /// the node's native calls ran and no hook reads an input a second
    /// time.</item>
    /// <item>The value is thread-static, so another thread never sees it. It
    /// holds no game, Unity or Harmony type: the hooks do the patching, this
    /// class decides.</item>
    /// </list>
    ///
    /// Known limits: a node input evaluated before the native call is inside
    /// the scope, and anything a node does after it calls an output is not
    /// seen.
    /// </summary>
    public static class PresentationHandlerScope
    {
        private const byte InputUnread = 0;
        private const byte InputFalse = 1;
        private const byte InputTrue = 2;

        [ThreadStatic]
        private static PresentationScopedNode armed;

        // The port whose read the armed node is watched by, and what it read.
        [ThreadStatic]
        private static object watchedInput;

        [ThreadStatic]
        private static byte observedInput;

        /// <summary>
        /// What <see cref="Arm(PresentationScopedNode, object)"/> displaced. A
        /// default mark changes nothing when put back, so a finalizer whose
        /// prefix never ran leaves the scope as it found it.
        /// </summary>
        public readonly struct Mark
        {
            internal readonly PresentationScopedNode Previous;
            internal readonly object PreviousInput;
            internal readonly byte PreviousObserved;
            internal readonly bool Armed;

            internal Mark(PresentationScopedNode previous, object previousInput, byte previousObserved)
            {
                Previous = previous;
                PreviousInput = previousInput;
                PreviousObserved = previousObserved;
                Armed = true;
            }
        }

        /// <summary>
        /// The node that is doing its own work on this thread;
        /// <see cref="PresentationScopedNode.None"/> when none is.
        /// </summary>
        public static PresentationScopedNode Armed
        {
            get { return armed; }
        }

        /// <summary>
        /// Arm the scope with a node that watches no input and return what it
        /// displaced. A value that names no node arms nothing and returns a
        /// mark that puts back nothing.
        /// </summary>
        public static Mark Arm(PresentationScopedNode node)
        {
            return Arm(node, null);
        }

        /// <summary>
        /// Arm the scope with a node and the port of the input it is watched
        /// by, and return what it displaced. The port is kept only for a node
        /// whose table allows the read, and nothing is read from it here.
        /// </summary>
        public static Mark Arm(PresentationScopedNode node, object input)
        {
            if (node == PresentationScopedNode.None || !Enum.IsDefined(typeof(PresentationScopedNode), node))
                return default(Mark);

            Mark mark = new Mark(armed, watchedInput, observedInput);
            armed = node;
            watchedInput = Allows(node, PresentationScopedCall.ReadFilterRemove) ? input : null;
            observedInput = InputUnread;
            return mark;
        }

        /// <summary>Put back what <see cref="Arm(PresentationScopedNode, object)"/> displaced.</summary>
        public static void PutBack(Mark mark)
        {
            if (!mark.Armed)
                return;

            armed = mark.Previous;
            watchedInput = mark.PreviousInput;
            observedInput = mark.PreviousObserved;
        }

        /// <summary>
        /// A read of a boolean input, as the hook on the read reports it. It
        /// runs for every such read in the game, so the common case, nothing
        /// armed, costs one thread-static read. The armed node records only a
        /// read of its own watched port, and only when its table allows the
        /// read: a read of any other port, such as an upstream value the port
        /// is bound to, is not the node's own.
        /// </summary>
        public static void ObserveInput(object port, bool value)
        {
            if (armed == PresentationScopedNode.None)
                return;

            if (port == null || !ReferenceEquals(port, watchedInput) ||
                !Allows(armed, PresentationScopedCall.ReadFilterRemove))
            {
                return;
            }

            observedInput = value ? InputTrue : InputFalse;
        }

        /// <summary>
        /// A node's own work is over because it called an output. It runs for
        /// every flow call of the game, so it reads and clears thread-static
        /// values, allocates nothing and cannot throw. It returns what the
        /// armed node did, or the default value when none was armed.
        /// </summary>
        public static PresentationScopeEnd End()
        {
            PresentationScopedNode node = armed;
            if (node == PresentationScopedNode.None)
                return default(PresentationScopeEnd);

            byte observed = observedInput;
            armed = PresentationScopedNode.None;
            watchedInput = null;
            observedInput = InputUnread;
            return new PresentationScopeEnd(node, observed != InputUnread, observed == InputTrue);
        }

        /// <summary>Whether the armed node's own work may reach this call.</summary>
        public static bool Allows(PresentationScopedCall call)
        {
            return Allows(armed, call);
        }

        /// <summary>
        /// The calls each node's own work may reach, one exhaustive switch
        /// whose default allows nothing. A node reaches a call directly, or
        /// through the game method it calls: <c>Flow_DonateToBox</c> plays
        /// through <c>Sounds.PlaySound</c>, <c>Flow_PlayerEnable</c> starts and
        /// ends the interacting NPC's music through the audio engine's NPC
        /// interaction methods and sets the HUD alpha through the player
        /// switch, and <c>Flow_AffectCinematic</c> sets it through the
        /// cinematic switch.
        /// </summary>
        public static bool Allows(PresentationScopedNode node, PresentationScopedCall call)
        {
            switch (node)
            {
                case PresentationScopedNode.PlaySound:
                case PresentationScopedNode.CameraShake:
                    return call == PresentationScopedCall.PlaySound;
                case PresentationScopedNode.DonateToBox:
                    return call == PresentationScopedCall.PlaySound || call == PresentationScopedCall.ShowBubble;
                case PresentationScopedNode.StopSound:
                    return call == PresentationScopedCall.StopAllOfSound ||
                           call == PresentationScopedCall.FadeOutAllOfSound;
                case PresentationScopedNode.FadeSoundToVolume:
                    return call == PresentationScopedCall.FadeSoundGroupToVolume;
                case PresentationScopedNode.PausePlaylist:
                    return call == PresentationScopedCall.PausePlaylist ||
                           call == PresentationScopedCall.UnpausePlaylist;
                case PresentationScopedNode.OvrMusic:
                    return call == PresentationScopedCall.PlayOvrMusic ||
                           call == PresentationScopedCall.StopOvrMusic;
                case PresentationScopedNode.PlayerEnable:
                    return call == PresentationScopedCall.PlayOvrMusic ||
                           call == PresentationScopedCall.StopOvrMusic ||
                           call == PresentationScopedCall.ChangeHudAlpha;
                case PresentationScopedNode.PlayAmbient:
                    return call == PresentationScopedCall.StopPlaylist ||
                           call == PresentationScopedCall.TriggerPlaylistClip;
                case PresentationScopedNode.TransitionToSnapshot:
                    return call == PresentationScopedCall.TransitionToSnapshot;
                case PresentationScopedNode.CameraFilterVcrGlitch:
                case PresentationScopedNode.CameraFilterTvWideScreen:
                case PresentationScopedNode.AddCameraFilterSceneInThePast:
                    return call == PresentationScopedCall.ReadFilterRemove;
                case PresentationScopedNode.HudEnable:
                    return call == PresentationScopedCall.EnableHud;
                case PresentationScopedNode.AffectCinematic:
                    return call == PresentationScopedCall.ChangeHudAlpha;
                case PresentationScopedNode.TeleportWithFade:
                    return call == PresentationScopedCall.TeleportWithFade;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The filter a screen-filter node adds or removes: one filter for each
        /// of the three nodes, and none for any other node. The vocabulary
        /// names a filter by the node that makes it, as its checkpoint counts
        /// layers by it.
        /// </summary>
        public static bool TryFilterOf(PresentationScopedNode node, out PresentationFilterKind filter)
        {
            switch (node)
            {
                case PresentationScopedNode.CameraFilterVcrGlitch:
                    filter = PresentationFilterKind.VcrGlitch;
                    return true;
                case PresentationScopedNode.CameraFilterTvWideScreen:
                    filter = PresentationFilterKind.TvWideScreen;
                    return true;
                case PresentationScopedNode.AddCameraFilterSceneInThePast:
                    filter = PresentationFilterKind.SceneInThePast;
                    return true;
                default:
                    filter = PresentationFilterKind.None;
                    return false;
            }
        }
    }
}
