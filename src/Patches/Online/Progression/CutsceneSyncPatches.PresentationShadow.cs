using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The presentation command lane in shadow mode, on the initiator's side.
    /// When this player announces a cutscene as its initiator, a shadow
    /// presentation opens beside it and follows the cutscene's own record: its
    /// letterbox, native fades, the two camera commands, the cinematic flight,
    /// the timed cinematic, the shake, the subtitle line, the illustration and
    /// its panel, the corner line, the perspective text, a tutorial window, the
    /// intro a Flow node plays, the sounds of the audio nodes, the screen
    /// filters and the HUD are sent as presentation commands, and
    /// the presentation ends when the record completes, is aborted, hands its
    /// run to a remote mirror or expires; when the record leaves its world, the
    /// transport drops the presentation without an end. The cutscene messages
    /// observers act on are sent as before, and nothing here changes what any
    /// player sees.
    ///
    /// Every hook is observe-only: it returns nothing, never asks the game to
    /// skip its method and catches everything, so a fault costs one capped log
    /// line and the frame, never the cutscene. A hook emits only for an open
    /// shadow presentation whose record is this player's own, live and not
    /// mirroring, and never while this machine runs another player's script for
    /// presentation; the intro, which every machine plays itself, opens none.
    /// </summary>
    public static partial class CutsceneSyncPatches
    {
        private const int MaximumPresentationShadowFaultLogs = 16;

        // The game's illustration fade: ShowIllustration tweens the shown
        // sprite's alpha to 1 and a replaced or cleared one's to 0 over this.
        private const float PresentationShadowIllustrationFadeSeconds = 0.5f;

        // The initiator record the open shadow presentation follows, and the
        // presentation's id in the transport's emitter.
        private static LocalSyncedCutscene presentationShadowRecord;
        private static uint presentationShadowId;
        private static int presentationShadowFaultLogs;

        /// <summary>True while a shadow presentation is open; a cheap test for the hooks.</summary>
        internal static bool HasOpenPresentationShadow => presentationShadowRecord != null;

        /// <summary>
        /// Opens the shadow presentation of the cutscene this player just
        /// announced and registered, after ending one that is still open, and
        /// returns the record unchanged.
        /// </summary>
        private static LocalSyncedCutscene BeginPresentationShadow(LocalSyncedCutscene record)
        {
            try
            {
                if (presentationShadowRecord != null)
                {
                    PresentationEndCause previous = PresentationShadowEndCause(presentationShadowRecord);
                    EndPresentationShadow(previous == PresentationEndCause.None
                        ? PresentationEndCause.Superseded
                        : previous);
                }

                if (record == null || record.MirrorsRemoteExecution || IsApplyingRemotePresentation ||
                    GameLoadSync.Instance?.IsInIntroPhase == true ||
                    OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                {
                    return record;
                }

                uint id = SteamP2PManager.Instance?.BeginPresentationShadow(
                    record.ScriptName, record.OriginWorldPos) ?? 0U;
                if (id != 0U)
                {
                    presentationShadowRecord = record;
                    presentationShadowId = id;
                }
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("open", ex);
            }

            return record;
        }

        /// <summary>The letterbox, after the game started its tween; its duration is the game's.</summary>
        private static void EmitPresentationShadowLetterbox(bool show)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                {
                    SteamP2PManager.Instance?.EmitPresentationShadowLetterbox(
                        presentationShadowId, show, CameraTools.cinematics.LetterboxAnimDuration);
                }
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("letterbox", ex);
            }
        }

        /// <summary>
        /// A native fade the game is about to run: <c>CameraTools.Fade</c>
        /// covers the screen and <c>UnFade</c> reveals it. Black when the
        /// caller names no colour, as the game's own default.
        /// </summary>
        internal static void EmitPresentationShadowFade(bool fadeIn, float? time, Color? color)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                Color shown = color ?? Color.black;
                SteamP2PManager.Instance?.EmitPresentationShadowFade(
                    presentationShadowId, fadeIn, time,
                    ColorByte(shown.r), ColorByte(shown.g), ColorByte(shown.b), ColorByte(shown.a));
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("fade", ex);
            }
        }

        /// <summary>The camera command this player just broadcast as op 78, or held for promotion.</summary>
        private static void EmitPresentationShadowCamera(CutsceneCameraState state)
        {
            if (presentationShadowRecord == null || state == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                SteamP2PManager p2p = SteamP2PManager.Instance;
                if (state.FlyBack)
                {
                    p2p?.EmitPresentationShadowCameraFlyBack(presentationShadowId, state.Duration);
                }
                else
                {
                    p2p?.EmitPresentationShadowCameraFlyTo(
                        presentationShadowId, state.TargetUniqueId, state.TargetObjId,
                        state.TargetCustomTag, state.TargetName, state.TargetPosition, state.Duration);
                }
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("camera", ex);
            }
        }

        private static void EmitPresentationShadowCameraBack(float duration)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowCameraFlyBack(presentationShadowId, duration);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("camera", ex);
            }
        }

        /// <summary>
        /// A cinematic flight the game is about to run, with the duration the
        /// node kept: <c>Flow_CameraCinematicFly</c> stores the last non-zero
        /// input, 0.7 s at first. The target is one form: a player avatar is
        /// the member, any other world object its unique id with the object id
        /// and tag as fallbacks, and a transform no world object owns its name.
        /// A target that names nothing, and an avatar no member of this session
        /// owns, send nothing.
        /// </summary>
        internal static void EmitPresentationShadowCameraCinematicFly(Transform target, float duration)
        {
            if (presentationShadowRecord == null || target == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                WorldGameObject targetWgo = target.GetComponentInParent<WorldGameObject>();
                ulong memberId = PresentationShadowCameraMemberId(targetWgo);
                long uniqueId = 0L;
                string objId = "";
                string customTag = "";
                string name = "";
                if (memberId == 0UL)
                {
                    // An avatar's unique id and name are this machine's own, so
                    // only its member could name it to another player.
                    if (targetWgo != null && targetWgo.is_player)
                        return;

                    if (targetWgo != null && targetWgo.unique_id != 0L)
                    {
                        uniqueId = targetWgo.unique_id;
                        objId = targetWgo.obj_id ?? "";
                        customTag = targetWgo.custom_tag ?? "";
                    }
                    else
                    {
                        name = target.name ?? "";
                        if (name.Length == 0)
                            return;
                    }
                }

                SteamP2PManager.Instance?.EmitPresentationShadowCameraCinematicFly(
                    presentationShadowId, uniqueId, objId, customTag, memberId, name,
                    target.position, duration);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("cinematic camera", ex);
            }
        }

        /// <summary>
        /// A timed cinematic the game is about to run: the object it eases to
        /// and the hold the node passes. The target is a world object or a
        /// member's avatar; an avatar no member of this session owns, and any
        /// other object without a unique id, send nothing.
        /// </summary>
        internal static void EmitPresentationShadowCameraCinematics(WorldGameObject target, float holdSeconds)
        {
            if (presentationShadowRecord == null || target == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                ulong memberId = PresentationShadowCameraMemberId(target);
                long uniqueId = 0L;
                string objId = "";
                string customTag = "";
                if (memberId == 0UL)
                {
                    if (target.is_player || target.unique_id == 0L)
                        return;

                    uniqueId = target.unique_id;
                    objId = target.obj_id ?? "";
                    customTag = target.custom_tag ?? "";
                }

                SteamP2PManager.Instance?.EmitPresentationShadowCameraCinematics(
                    presentationShadowId, uniqueId, objId, customTag, memberId, holdSeconds);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("cinematics", ex);
            }
        }

        /// <summary>A camera shake the game is about to run, by its preset's name.</summary>
        internal static void EmitPresentationShadowCameraShake(string presetName)
        {
            if (presentationShadowRecord == null || string.IsNullOrEmpty(presetName))
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowCameraShake(
                        presentationShadowId, presetName);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("camera shake", ex);
            }
        }

        /// <summary>
        /// The session member whose avatar this world object is, or zero when it
        /// is no avatar or no member of this session names it. A member id is
        /// the authenticated Steam id the session uses, never a world object id:
        /// this player's own is the local actor its presentation opened under,
        /// and a remote player's is the id the session keys its avatar by.
        /// </summary>
        private static ulong PresentationShadowCameraMemberId(WorldGameObject wgo)
        {
            if (wgo == null || !wgo.is_player)
                return 0UL;

            var coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled)
                return 0UL;

            PlayerComponent avatar = wgo.GetComponent<PlayerComponent>();
            if (avatar == null)
                return 0UL;
            if (ReferenceEquals(avatar, coop.LocalPlayerComponent))
                return SteamP2PManager.Instance?.PresentationShadowLocalMemberId(presentationShadowId) ?? 0UL;

            var remotes = coop.GetRemotePlayersSnapshot();
            for (int i = 0; i < remotes.Count; i++)
            {
                if (ReferenceEquals(remotes[i].Value, avatar))
                    return remotes[i].Key.m_SteamID;
            }

            return 0UL;
        }

        // The audio kinds. The hooks on the game's native sound methods are
        // global, so each of them asks the handler scope before it calls one of
        // these, and each of these asks it again: a sound is sent only while an
        // audio Flow node whose own work includes that native call is running
        // its handler, which the node's prefix armed and the next output call
        // ends (PresentationShadowScopePatches.cs and
        // PresentationShadowAudioPatches.cs). Nothing else reaches a command,
        // so interface, tool, world and zone sounds are never sent.

        // The playlist Flow_PlayAmbient stops and gives a clip: the game's ambient.
        private const string PresentationShadowAmbientPlaylist = "ambient";

        /// <summary>
        /// A sound an audio node just played, by the sound group it was asked
        /// for. Whether it loops is the flag of the variation that played,
        /// which the hook read from the native result.
        /// </summary>
        /// <summary>
        /// A floating bubble a Flow node showed at a world position, the donation box's money text. Sent only
        /// while the node's own work is armed with the bubble call, and only for the open presentation.
        /// </summary>
        internal static void EmitPresentationShadowBubble(Vector3 position, string text, PresentationBubbleColor color)
        {
            if (presentationShadowRecord == null || !PresentationHandlerScope.Allows(PresentationScopedCall.ShowBubble))
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowBubble(
                        presentationShadowId, color, position, text);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("bubble", ex);
            }
        }

        internal static void EmitPresentationShadowAudioCue(string soundName, bool looping)
        {
            if (presentationShadowRecord == null || !PresentationHandlerScope.Allows(PresentationScopedCall.PlaySound))
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowAudioCue(
                        presentationShadowId, soundName, looping);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("audio cue", ex);
            }
        }

        /// <summary>
        /// A sound stopped by an audio node: at once, or faded out over the time
        /// the fade-out call was given.
        /// </summary>
        internal static void EmitPresentationShadowAudioStop(
            PresentationScopedCall call, string soundName, float fadeSeconds)
        {
            if (presentationShadowRecord == null ||
                (call != PresentationScopedCall.StopAllOfSound && call != PresentationScopedCall.FadeOutAllOfSound) ||
                !PresentationHandlerScope.Allows(call))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowAudioStop(
                        presentationShadowId, soundName,
                        call == PresentationScopedCall.FadeOutAllOfSound ? fadeSeconds : 0f);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("audio stop", ex);
            }
        }

        /// <summary>A sound group an audio node fades to a volume over a time.</summary>
        internal static void EmitPresentationShadowAudioGroupVolume(
            string groupName, float volume, float fadeSeconds)
        {
            if (presentationShadowRecord == null ||
                !PresentationHandlerScope.Allows(PresentationScopedCall.FadeSoundGroupToVolume))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowAudioGroupVolume(
                        presentationShadowId, groupName, volume, fadeSeconds);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("audio volume", ex);
            }
        }

        /// <summary>A playlist an audio node paused or unpaused by name.</summary>
        internal static void EmitPresentationShadowPlaylistPause(PresentationScopedCall call, string playlistName)
        {
            if (presentationShadowRecord == null ||
                (call != PresentationScopedCall.PausePlaylist && call != PresentationScopedCall.UnpausePlaylist) ||
                !PresentationHandlerScope.Allows(call))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowPlaylistPause(
                        presentationShadowId, playlistName, call == PresentationScopedCall.PausePlaylist);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("playlist", ex);
            }
        }

        /// <summary>
        /// An override track an audio node, or the interacting NPC's music the
        /// player node starts or ends, pushed or removed. An empty id with the
        /// stop call is the game's stop-all form.
        /// </summary>
        internal static void EmitPresentationShadowMusicOverride(PresentationScopedCall call, string trackName)
        {
            if (presentationShadowRecord == null ||
                (call != PresentationScopedCall.PlayOvrMusic && call != PresentationScopedCall.StopOvrMusic) ||
                !PresentationHandlerScope.Allows(call))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowMusicOverride(
                        presentationShadowId, trackName, call == PresentationScopedCall.PlayOvrMusic);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("music override", ex);
            }
        }

        /// <summary>
        /// The ambient playlist an audio node stopped or gave a clip. Any other
        /// playlist is not the ambient, and a clip call without a clip would
        /// read as a stop, so neither is sent.
        /// </summary>
        internal static void EmitPresentationShadowAmbientPlay(
            PresentationScopedCall call, string playlistName, string clipName)
        {
            if (presentationShadowRecord == null ||
                (call != PresentationScopedCall.StopPlaylist && call != PresentationScopedCall.TriggerPlaylistClip) ||
                !string.Equals(playlistName, PresentationShadowAmbientPlaylist, StringComparison.Ordinal) ||
                (call == PresentationScopedCall.TriggerPlaylistClip && string.IsNullOrEmpty(clipName)) ||
                !PresentationHandlerScope.Allows(call))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowAmbientPlay(
                        presentationShadowId, call == PresentationScopedCall.TriggerPlaylistClip ? clipName : "");
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("ambient", ex);
            }
        }

        /// <summary>A mixer snapshot an audio node transitioned to, over the time it was given.</summary>
        internal static void EmitPresentationShadowAudioSnapshot(string snapshotName, float transitionSeconds)
        {
            if (presentationShadowRecord == null ||
                !PresentationHandlerScope.Allows(PresentationScopedCall.TransitionToSnapshot))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowAudioSnapshot(
                        presentationShadowId, snapshotName, transitionSeconds);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("audio snapshot", ex);
            }
        }

        // The screen filters and the HUD. A filter node adds or removes its
        // components after one read of its "Remove filter?" input, so the
        // handler scope records that read and the node's first output call
        // reports it, after the node's native calls ran
        // (PresentationShadowFilterPatches.cs). The HUD hooks sit on the two
        // native methods that change it and, like the audio hooks, ask the
        // scope first and are asked again here (PresentationShadowHudPatches.cs).

        /// <summary>
        /// A watched node's own work ended, at its first output call. Only a
        /// screen-filter node has something to report: the filter it adds or
        /// removes, on when the "Remove filter?" input the node read was false.
        /// It is sent for every run of the node, so an "off" is never lost, and
        /// only after the node's native calls ran, because it is the output
        /// call that reports it. A filter node whose read the hook did not see
        /// sends nothing and leaves one capped log line.
        /// </summary>
        internal static void CompletePresentationShadowScope(PresentationScopeEnd ended)
        {
            PresentationFilterKind filter;
            if (presentationShadowRecord == null ||
                !PresentationHandlerScope.TryFilterOf(ended.Node, out filter))
            {
                return;
            }

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                if (!ended.InputObserved)
                {
                    ReportPresentationShadowFault(
                        "screen filter", new InvalidOperationException("the node's read of its input was not seen"));
                    return;
                }

                SteamP2PManager.Instance?.EmitPresentationShadowFilter(
                    presentationShadowId, filter, !ended.Input);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("screen filter", ex);
            }
        }

        /// <summary>
        /// The HUD object a Flow node just switched on or off. The emitter
        /// combines it with the alpha and sends only a change.
        /// </summary>
        internal static void EmitPresentationShadowHudObject(bool active)
        {
            if (presentationShadowRecord == null ||
                !PresentationHandlerScope.Allows(PresentationScopedCall.EnableHud))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowHudObject(presentationShadowId, active);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("hud", ex);
            }
        }

        /// <summary>
        /// The HUD alpha a Flow node just set to full or to nothing. The
        /// emitter combines it with the HUD object and sends only a change.
        /// </summary>
        internal static void EmitPresentationShadowHudAlpha(bool shown)
        {
            if (presentationShadowRecord == null ||
                !PresentationHandlerScope.Allows(PresentationScopedCall.ChangeHudAlpha))
            {
                return;
            }

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowHudAlpha(presentationShadowId, shown);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("hud", ex);
            }
        }

        /// <summary>
        /// The subtitle line about to be set, by the key the game localises.
        /// An empty key hides the line.
        /// </summary>
        internal static void EmitPresentationShadowSubtitle(string key)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowSubtitle(presentationShadowId, key);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("subtitle", ex);
            }
        }

        /// <summary>
        /// The illustration the game just showed, or cleared with an empty name.
        /// It stays until the panel or another illustration changes it. The time
        /// is the game's own: <c>IllustrationsGUI.ShowIllustration</c> fades an
        /// illustration in, and the one it replaces or clears out, over half a
        /// second each.
        /// </summary>
        internal static void EmitPresentationShadowIllustration(string illustrationName)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowIllustration(
                        presentationShadowId, !string.IsNullOrEmpty(illustrationName),
                        illustrationName, PresentationShadowIllustrationFadeSeconds);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("illustration", ex);
            }
        }

        /// <summary>
        /// The panel state the game just left, after its own open or close ran.
        /// Both also clear the label and the illustration. The close clears the
        /// label through <c>SetText</c>, whose hook sends its hide, but the open
        /// writes the label directly, so an open sends the label's hide here,
        /// before the panel; the emitter sends it only while a line is shown.
        /// Both clear the illustration through <c>ShowIllustration</c>, whose
        /// hook sends that.
        /// </summary>
        internal static void EmitPresentationShadowIllustrationPanel(bool open, bool withDarkBackground)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting())
                    return;

                SteamP2PManager p2p = SteamP2PManager.Instance;
                if (open)
                    p2p?.EmitPresentationShadowSubtitle(presentationShadowId, "");

                PresentationPanelState state = !open
                    ? PresentationPanelState.Closed
                    : withDarkBackground
                        ? PresentationPanelState.OpenDark
                        : PresentationPanelState.OpenClear;
                p2p?.EmitPresentationShadowIllustrationPanel(presentationShadowId, state);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("panel", ex);
            }
        }

        /// <summary>
        /// A corner line about to be shown. The native voice is mapped to the
        /// command's closed list; a voice that list cannot carry sends nothing.
        /// </summary>
        internal static void EmitPresentationShadowCornerTalk(int nativeVoiceId, string speakerSprite, string text)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting() ||
                    !PresentationVoicePolicy.TryFromNative(nativeVoiceId,
                        out PresentationVoice voice))
                    return;

                SteamP2PManager.Instance?.EmitPresentationShadowCornerTalk(
                    presentationShadowId, voice, speakerSprite, text);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("corner talk", ex);
            }
        }

        /// <summary>
        /// The corner line hidden, after the game starts sliding its speaker
        /// out. The emitter sends it only while a corner line is shown.
        /// </summary>
        internal static void EmitPresentationShadowCornerTalkHide()
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowCornerTalkHide(
                        presentationShadowId);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("corner talk", ex);
            }
        }

        /// <summary>
        /// The perspective text the game just started sliding. Only that it
        /// runs is sent: the text is the window prefab's own label, which each
        /// machine localises, and the speed is the prefab's.
        /// </summary>
        internal static void EmitPresentationShadowPerspectiveText()
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowPerspectiveText(
                        presentationShadowId);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("perspective text", ex);
            }
        }

        /// <summary>
        /// The perspective text reaching its own end: the window is about to
        /// start its closing fade. The emitter sends it only while a text this
        /// presentation started is held, so the end of a text that nothing here
        /// started sends nothing.
        /// </summary>
        internal static void EmitPresentationShadowPerspectiveTextEnd()
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowPerspectiveTextEnd(
                        presentationShadowId);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("perspective text", ex);
            }
        }

        /// <summary>
        /// A tutorial window a Flow node just opened, by the game's id for it.
        /// The id is sent as its code from the closed table, and an id outside
        /// the table sends nothing.
        /// </summary>
        internal static void EmitPresentationShadowTutorial(string tutorialId)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (!IsPresentationShadowEmitting() ||
                    !PresentationTutorialPolicy.TryFromNative(tutorialId, out ushort code))
                    return;

                SteamP2PManager.Instance?.EmitPresentationShadowTutorial(
                    presentationShadowId, code);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("tutorial", ex);
            }
        }

        /// <summary>
        /// The tutorial window closing. The emitter sends it only while a window
        /// this presentation opened is held: the game closes its window whether
        /// or not a node opened it.
        /// </summary>
        internal static void EmitPresentationShadowTutorialHide()
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowTutorialHide(
                        presentationShadowId);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("tutorial", ex);
            }
        }

        /// <summary>
        /// The intro a Flow node asked the game to play, with or without its
        /// words. The intro of a new game is no node's, and no presentation is
        /// open then.
        /// </summary>
        internal static void EmitPresentationShadowIntroPlay(bool noWords)
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                if (IsPresentationShadowEmitting())
                    SteamP2PManager.Instance?.EmitPresentationShadowIntroPlay(
                        presentationShadowId, PresentationShadowEmitter.IntroModeOf(noWords));
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("intro", ex);
            }
        }

        /// <summary>
        /// Once a frame: ends the shadow presentation when its record has, and
        /// lets the binding go when the transport dropped the presentation at a
        /// session boundary.
        /// </summary>
        private static void TickPresentationShadow()
        {
            if (presentationShadowRecord == null)
                return;

            try
            {
                SteamP2PManager p2p = SteamP2PManager.Instance;
                if (p2p == null || !p2p.IsPresentationShadowOpen(presentationShadowId))
                {
                    presentationShadowRecord = null;
                    presentationShadowId = 0U;
                    return;
                }

                PresentationEndCause cause = PresentationShadowEndCause(presentationShadowRecord);
                if (cause != PresentationEndCause.None)
                    EndPresentationShadow(cause);
            }
            catch (Exception ex)
            {
                presentationShadowRecord = null;
                presentationShadowId = 0U;
                ReportPresentationShadowFault("end", ex);
            }
        }

        internal static void ReportPresentationShadowFault(string hook, Exception ex)
        {
            if (presentationShadowFaultLogs >= MaximumPresentationShadowFaultLogs)
                return;

            presentationShadowFaultLogs++;
            CoopMod.Logger.LogWarning(
                "[PresentationShadow] The " + hook + " hook failed and sent nothing: " +
                (ex == null ? "unknown fault" : ex.Message));
        }

        /// <summary>
        /// The open shadow presentation may take a command: its record is still
        /// this player's live cutscene, and this machine is not running another
        /// player's script for presentation.
        /// </summary>
        private static bool IsPresentationShadowEmitting()
        {
            LocalSyncedCutscene record = presentationShadowRecord;
            return record != null && presentationShadowId != 0U && !IsApplyingRemotePresentation &&
                   PresentationShadowEndCause(record) == PresentationEndCause.None;
        }

        /// <summary>
        /// Why the record the shadow presentation follows has ended, or None
        /// while it is still this player's live cutscene.
        /// </summary>
        private static PresentationEndCause PresentationShadowEndCause(LocalSyncedCutscene record)
        {
            bool worldCurrent = TryCaptureRemoteCutsceneWorld(out object world, out ulong generation) &&
                                ReferenceEquals(world, record.WorldNamespace) &&
                                generation == record.WorldGeneration;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            bool sessionCurrent = p2p != null &&
                                  p2p.IsPresentationShadowSessionCurrent(presentationShadowId);
            bool recordStillRegistered = localSyncedCutscenes.Contains(record);
            bool timedOut = Time.realtimeSinceStartup - record.StartedAt > LOCAL_SYNCED_CUTSCENE_TTL;
            return PresentationShadowEndCausePolicy.Resolve(
                worldCurrent,
                sessionCurrent,
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true,
                record.CompletionSent,
                record.MirrorsRemoteExecution,
                record.PresentationAborted,
                recordStillRegistered,
                timedOut);
        }

        private static void EndPresentationShadow(PresentationEndCause cause)
        {
            uint id = presentationShadowId;
            presentationShadowRecord = null;
            presentationShadowId = 0U;
            if (id != 0U)
                SteamP2PManager.Instance?.EndPresentationShadow(id, cause);
        }

        private static byte ColorByte(float channel)
        {
            float scaled = channel * 255f;
            if (!(scaled > 0f))
                return 0;

            return scaled >= 255f ? (byte)255 : (byte)Mathf.RoundToInt(scaled);
        }
    }
}
