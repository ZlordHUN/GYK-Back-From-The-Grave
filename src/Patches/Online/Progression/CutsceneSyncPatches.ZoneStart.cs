using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    // Slice f-zonestarts (note FB). The one guest hold for a lobby-host script: GS.RunFlowScript
    // (RunFlowScript_Prefix) and a GD zone entry (GDZoneStartPatches) both use it, so a guest asks the host with the
    // same scene.start:v1 request and its own position. The decision is made by the caller and by SceneStartSend.
    public static partial class CutsceneSyncPatches
    {
        internal static bool HoldLobbyHostStartForGuest(string uscript_name, object on_finished)
        {
            Vector3 guestPosition = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            bool held = Multiplayer.SceneStartSend.TryHoldAndAsk(
                uscript_name,
                MainGame.me?.player?.unique_id ?? 0L,
                guestPosition.x,
                guestPosition.y,
                guestPosition.z,
                GetLocalPlayerZoneId(),
                MainGame.me?.player,
                on_finished,
                UnityEngine.Time.realtimeSinceStartup);
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Suppressed lobby-host-owned FlowScript " +
                $"\"{uscript_name}\" on non-host peer" +
                (held ? "; asked the host to approve it" : ""));
            return held;
        }

        /// <summary>
        /// A zone entry creates its script below RunFlowScript, so no other hook notes it as a possible cutscene.
        /// Note it here the same way: it is shared with nearby players only if it then shows cinematic bars
        /// (TweenLetterbox_Prefix). A zone script that only changes music or weather stays this player's own.
        /// </summary>
        internal static void RecordZoneScriptStart(string scriptName) =>
            RecordPotentialCinematic(scriptName);
    }
}
