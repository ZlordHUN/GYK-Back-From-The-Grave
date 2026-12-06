using System;
using System.Reflection;
using DarkTonic.MasterAudio;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for the sounds the audio Flow nodes make through the
    /// sound engine's static methods. Those methods are global: interface
    /// clicks, tools, world loops, animation events and the mod's own
    /// transitions call them too, so every hook asks the handler scope first and
    /// does nothing unless an audio node whose own work includes that call is
    /// running its handler. The sound is sent after the engine played it, by
    /// the group it was asked for and the loop flag of the variation that
    /// played, which the native result names; a clip on the ambient playlist is
    /// sent only when the playlist accepted it. Nothing is applied, and the
    /// class is installed only when every method, return type and parameter
    /// name the hooks bind to exists.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowAudioSoundPatches
    {
        internal static bool ShouldPatch(Type masterAudioType)
        {
            if (masterAudioType == null)
                return false;

            MethodInfo play = PresentationShadowScopeNative.Find(
                masterAudioType, "PlaySound",
                typeof(string), typeof(float), typeof(float?), typeof(float), typeof(string), typeof(double?),
                typeof(bool), typeof(bool));
            MethodInfo stop = PresentationShadowScopeNative.Find(
                masterAudioType, "StopAllOfSound", typeof(string));
            MethodInfo fadeOut = PresentationShadowScopeNative.Find(
                masterAudioType, "FadeOutAllOfSound", typeof(string), typeof(float));
            MethodInfo volume = PresentationShadowScopeNative.Find(
                masterAudioType, "FadeSoundGroupToVolume",
                typeof(string), typeof(float), typeof(float), typeof(Action), typeof(bool), typeof(bool));
            MethodInfo pause = PresentationShadowScopeNative.Find(
                masterAudioType, "PausePlaylist", typeof(string));
            MethodInfo unpause = PresentationShadowScopeNative.Find(
                masterAudioType, "UnpausePlaylist", typeof(string));
            MethodInfo stopList = PresentationShadowScopeNative.Find(
                masterAudioType, "StopPlaylist", typeof(string));
            MethodInfo clip = PresentationShadowScopeNative.Find(
                masterAudioType, "TriggerPlaylistClip", typeof(string), typeof(string));
            return PresentationShadowScopeNative.Shaped(play, true, typeof(PlaySoundResult), "sType") &&
                   PresentationShadowScopeNative.Shaped(stop, true, typeof(void), "sType") &&
                   PresentationShadowScopeNative.Shaped(fadeOut, true, typeof(void), "sType", "fadeTime") &&
                   PresentationShadowScopeNative.Shaped(
                       volume, true, typeof(void), "sType", "newVolume", "fadeTime") &&
                   PresentationShadowScopeNative.Shaped(pause, true, typeof(void), "playlistControllerName") &&
                   PresentationShadowScopeNative.Shaped(unpause, true, typeof(void), "playlistControllerName") &&
                   PresentationShadowScopeNative.Shaped(stopList, true, typeof(void), "playlistControllerName") &&
                   PresentationShadowScopeNative.Shaped(
                       clip, true, typeof(bool), "playlistControllerName", "clipName");
        }

        private static bool Prepare() => ShouldPatch(typeof(MasterAudio));

        [HarmonyPatch(
            typeof(MasterAudio),
            "PlaySound",
            new[]
            {
                typeof(string), typeof(float), typeof(float?), typeof(float), typeof(string), typeof(double?),
                typeof(bool), typeof(bool)
            })]
        [HarmonyPostfix]
        private static void PlaySoundPostfix(string sType, PlaySoundResult __result)
        {
            try
            {
                if (!PresentationHandlerScope.Allows(PresentationScopedCall.PlaySound) ||
                    !CutsceneSyncPatches.HasOpenPresentationShadow ||
                    __result == null || !__result.SoundPlayed || __result.ActingVariation == null)
                {
                    return;
                }

                CutsceneSyncPatches.EmitPresentationShadowAudioCue(sType, __result.ActingVariation.AudioLoops);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("audio cue", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "StopAllOfSound", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void StopAllOfSoundPrefix(string sType)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.StopAllOfSound) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAudioStop(
                        PresentationScopedCall.StopAllOfSound, sType, 0f);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("audio stop", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "FadeOutAllOfSound", new[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        private static void FadeOutAllOfSoundPrefix(string sType, float fadeTime)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.FadeOutAllOfSound) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAudioStop(
                        PresentationScopedCall.FadeOutAllOfSound, sType, fadeTime);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("audio stop", ex);
            }
        }

        [HarmonyPatch(
            typeof(MasterAudio),
            "FadeSoundGroupToVolume",
            new[]
            {
                typeof(string), typeof(float), typeof(float), typeof(Action), typeof(bool), typeof(bool)
            })]
        [HarmonyPrefix]
        private static void FadeSoundGroupToVolumePrefix(string sType, float newVolume, float fadeTime)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.FadeSoundGroupToVolume) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAudioGroupVolume(sType, newVolume, fadeTime);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("audio volume", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "PausePlaylist", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void PausePlaylistPrefix(string playlistControllerName)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.PausePlaylist) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowPlaylistPause(
                        PresentationScopedCall.PausePlaylist, playlistControllerName);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("playlist", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "UnpausePlaylist", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void UnpausePlaylistPrefix(string playlistControllerName)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.UnpausePlaylist) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowPlaylistPause(
                        PresentationScopedCall.UnpausePlaylist, playlistControllerName);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("playlist", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "StopPlaylist", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void StopPlaylistPrefix(string playlistControllerName)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.StopPlaylist) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAmbientPlay(
                        PresentationScopedCall.StopPlaylist, playlistControllerName, "");
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("ambient", ex);
            }
        }

        [HarmonyPatch(typeof(MasterAudio), "TriggerPlaylistClip", new[] { typeof(string), typeof(string) })]
        [HarmonyPostfix]
        private static void TriggerPlaylistClipPostfix(
            string playlistControllerName, string clipName, bool __result)
        {
            try
            {
                if (__result && PresentationHandlerScope.Allows(PresentationScopedCall.TriggerPlaylistClip) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAmbientPlay(
                        PresentationScopedCall.TriggerPlaylistClip, playlistControllerName, clipName);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("ambient", ex);
            }
        }
    }

    /// <summary>
    /// Observe-only hooks for the override music and the mixer snapshot an
    /// audio node starts through the game's audio engine. The engine's
    /// override list also carries zone, dungeon, NPC and vendor music, so each
    /// hook asks the handler scope and sends nothing unless an audio node whose
    /// own work includes the call is running its handler. The calls come
    /// before the engine runs them, with the arguments the engine was given.
    /// Nothing is applied, and the class is installed only when every method
    /// and parameter name the hooks bind to exists.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowAudioEnginePatches
    {
        internal static bool ShouldPatch(Type audioEngineType)
        {
            if (audioEngineType == null)
                return false;

            MethodInfo play = PresentationShadowScopeNative.Find(audioEngineType, "PlayOvrMusic", typeof(string));
            MethodInfo stop = PresentationShadowScopeNative.Find(
                audioEngineType, "StopOvrMusic", typeof(string), typeof(bool));
            MethodInfo snapshot = PresentationShadowScopeNative.Find(
                audioEngineType, "TransitionToSnapshot", typeof(string), typeof(float));
            return PresentationShadowScopeNative.Shaped(play, false, typeof(void), "music_id") &&
                   PresentationShadowScopeNative.Shaped(stop, false, typeof(void), "music_id") &&
                   PresentationShadowScopeNative.Shaped(
                       snapshot, false, typeof(void), "snapshot_name", "time_to_reach");
        }

        private static bool Prepare() => ShouldPatch(typeof(SmartAudioEngine));

        [HarmonyPatch(typeof(SmartAudioEngine), "PlayOvrMusic", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void PlayOvrMusicPrefix(string music_id)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.PlayOvrMusic) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowMusicOverride(
                        PresentationScopedCall.PlayOvrMusic, music_id);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("music override", ex);
            }
        }

        [HarmonyPatch(typeof(SmartAudioEngine), "StopOvrMusic", new[] { typeof(string), typeof(bool) })]
        [HarmonyPrefix]
        private static void StopOvrMusicPrefix(string music_id)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.StopOvrMusic) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowMusicOverride(
                        PresentationScopedCall.StopOvrMusic, music_id);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("music override", ex);
            }
        }

        [HarmonyPatch(typeof(SmartAudioEngine), "TransitionToSnapshot", new[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        private static void TransitionToSnapshotPrefix(string snapshot_name, float time_to_reach)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.TransitionToSnapshot) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowAudioSnapshot(snapshot_name, time_to_reach);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("audio snapshot", ex);
            }
        }
    }

    /// <summary>
    /// The shape of each audio node as the lane knows it, for the shared node
    /// hooks (PresentationShadowScopePatches.cs) to resolve. A native method
    /// that does not exist leaves a null in the node's requirements, which the
    /// resolver refuses, so only that node is skipped. <c>Flow_PlayerEnable</c>
    /// is the one node two groups share: its NPC interaction methods start and
    /// end the interacting NPC's music, and its player switch sets the HUD
    /// alpha, so it is armed once, here, for both.
    /// </summary>
    internal static class PresentationShadowAudioNodeShapes
    {
        internal static PresentationHandlerShape[] Shapes()
        {
            Type flow = typeof(Flow);
            Type engine = typeof(SmartAudioEngine);
            MethodInfo output = PresentationShadowScopeNative.Find(typeof(FlowOutput), "Call", flow);
            MethodInfo playSound = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "PlaySound",
                typeof(string), typeof(float), typeof(float?), typeof(float), typeof(string), typeof(double?),
                typeof(bool), typeof(bool));
            MethodInfo stopSound = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "StopAllOfSound", typeof(string));
            MethodInfo fadeOut = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "FadeOutAllOfSound", typeof(string), typeof(float));
            MethodInfo groupVolume = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "FadeSoundGroupToVolume",
                typeof(string), typeof(float), typeof(float), typeof(Action), typeof(bool), typeof(bool));
            MethodInfo pause = PresentationShadowScopeNative.Find(typeof(MasterAudio), "PausePlaylist", typeof(string));
            MethodInfo unpause = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "UnpausePlaylist", typeof(string));
            MethodInfo stopList = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "StopPlaylist", typeof(string));
            MethodInfo clip = PresentationShadowScopeNative.Find(
                typeof(MasterAudio), "TriggerPlaylistClip", typeof(string), typeof(string));
            MethodInfo playOvr = PresentationShadowScopeNative.Find(engine, "PlayOvrMusic", typeof(string));
            MethodInfo stopOvr = PresentationShadowScopeNative.Find(
                engine, "StopOvrMusic", typeof(string), typeof(bool));
            MethodInfo snapshot = PresentationShadowScopeNative.Find(
                engine, "TransitionToSnapshot", typeof(string), typeof(float));
            MethodInfo startNpc = PresentationShadowScopeNative.Find(
                engine, "OnStartNPCInteraction", typeof(ObjectDefinition));
            MethodInfo endNpc = PresentationShadowScopeNative.Find(
                engine, "OnEndNPCInteraction", typeof(ObjectDefinition));
            MethodInfo gameSound = PresentationShadowScopeNative.Find(
                typeof(Sounds), "PlaySound", typeof(string), typeof(Vector2?), typeof(bool), typeof(float));
            MethodInfo playerSwitch = PresentationShadowScopeNative.Find(
                typeof(GS), "SetPlayerEnable", typeof(bool), typeof(bool));
            MethodInfo hudAlpha = PresentationShadowScopeNative.Find(
                typeof(GUIElements), "ChangeHUDAlpha", typeof(bool), typeof(bool));

            return new[]
            {
                Closure(PresentationScopedNode.PlaySound, typeof(Flow_PlaySound),
                    new[]
                    {
                        Port("in_sound", typeof(ValueInput<string>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { playSound, output }, null),
                Closure(PresentationScopedNode.StopSound, typeof(Flow_StopSound),
                    new[]
                    {
                        Port("in_sound", typeof(ValueInput<string>)),
                        Port("in_stop_with_fade", typeof(ValueInput<bool>)),
                        Port("in_fade_value", typeof(ValueInput<float>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { stopSound, fadeOut, output }, null),
                Closure(PresentationScopedNode.FadeSoundToVolume, typeof(Flow_FadeSoundToVolume),
                    new[]
                    {
                        Port("in_sound", typeof(ValueInput<string>)),
                        Port("in_sound_volume", typeof(ValueInput<float>)),
                        Port("in_fade_value", typeof(ValueInput<float>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { groupVolume, output }, null),
                Closure(PresentationScopedNode.PausePlaylist, typeof(Flow_PausePlaylist),
                    new[]
                    {
                        Port("in_playlist_name", typeof(ValueInput<string>)),
                        Port("in_pause", typeof(ValueInput<bool>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { pause, unpause, output }, null),
                Closure(PresentationScopedNode.OvrMusic, typeof(Flow_OvrMusic),
                    new[]
                    {
                        Port("in_play", typeof(ValueInput<bool>)),
                        Port("in_music", typeof(ValueInput<string>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { playOvr, stopOvr, output }, null),
                Closure(PresentationScopedNode.PlayAmbient, typeof(Flow_PlayAmbient),
                    new[]
                    {
                        Port("in_sound", typeof(ValueInput<string>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { stopList, clip, output }, null),
                new PresentationHandlerShape(
                    PresentationScopedNode.TransitionToSnapshot, typeof(Flow_TransitionToSnapshot), flow,
                    "TransitionToSnapshot", null, new MethodBase[] { snapshot, output }, null),
                Closure(PresentationScopedNode.PlayerEnable, typeof(Flow_PlayerEnable),
                    new[]
                    {
                        Port("par_enable", typeof(ValueInput<bool>)),
                        Port("par_cinematic", typeof(ValueInput<bool>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { startNpc, endNpc, playerSwitch, output },
                    new[]
                    {
                        new PresentationHandlerNestedCall(startNpc, playOvr),
                        new PresentationHandlerNestedCall(endNpc, stopOvr),
                        new PresentationHandlerNestedCall(playerSwitch, hudAlpha)
                    }),
                Closure(PresentationScopedNode.CameraShake, typeof(Flow_CameraShake),
                    new[]
                    {
                        Port("in_mute_shake_sound", typeof(ValueInput<bool>)),
                        Port("<>4__this", typeof(Flow_CameraShake)),
                        Port("flow_finished", typeof(FlowOutput)),
                        Port("flow_immediate", typeof(FlowOutput))
                    },
                    new MethodBase[] { playSound, output }, null),
                Closure(PresentationScopedNode.DonateToBox, typeof(Flow_DonateToBox),
                    new[]
                    {
                        Port("<>4__this", typeof(Flow_DonateToBox)),
                        Port("par_wgo", typeof(ValueInput<WorldGameObject>)),
                        Port("par_money", typeof(ValueInput<float>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { gameSound, output },
                    new[] { new PresentationHandlerNestedCall(gameSound, playSound) })
            };
        }

        private static PresentationHandlerCapturedField Port(string name, Type type)
        {
            return PresentationShadowScopeNative.Port(name, type);
        }

        private static PresentationHandlerShape Closure(
            PresentationScopedNode node,
            Type nodeType,
            PresentationHandlerCapturedField[] fields,
            MethodBase[] requiredCalls,
            PresentationHandlerNestedCall[] nestedCalls)
        {
            return PresentationShadowScopeNative.Closure(node, nodeType, fields, requiredCalls, nestedCalls);
        }
    }
}
