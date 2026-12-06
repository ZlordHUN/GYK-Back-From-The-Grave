using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Slice f-zonestarts (note FB). A GD zone entry starts its flow script with CustomFlowScript.Create (GDZone.cs:96,
    /// reached from ExecuteEvent at GDZone.cs:88-96), and no RunFlowScript prefix sees that call. This prefix gives a
    /// catalog-bound zone script the same lobby-host policy the RunFlowScript prefix applies: a guest holds the start and
    /// asks the host (scene.start:v1) with its own position, and a host's approved one-use token lets it run. A start the
    /// policy lets run is recorded with ObserveFlowScriptStarted, as the RunFlowScript path records it. An unbound graph
    /// passes through untouched. The zone entry runs only on the entering player's own game (OnlineZonePatches).
    /// Every zone script that runs is also noted as a possible cutscene, as RunFlowScript_Prefix notes its scripts,
    /// so one that shows cinematic bars is shared with nearby players.
    /// </summary>
    [HarmonyPatch]
    public static class GDZoneStartPatches
    {
        [HarmonyPatch(typeof(GDZone), "ExecuteEvent")]
        [HarmonyPrefix]
        internal static bool ExecuteEvent_Prefix(GDZone.GDZoneEvent e)
        {
            string name = e?.flow_script?.name;
            if (string.IsNullOrEmpty(name))
                return true;

            bool bound = StoryCatalogRuntime.TryGetCutsceneForScript(name, out _);
            bool lobbyHost = bound && StoryCatalogRuntime.RequiresLobbyHostExecution(name);
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool online = onlineCoop?.IsOnlineCoopEnabled == true;
            ZoneStartAction action = ZoneStartPolicy.Decide(
                bound,
                lobbyHost,
                online,
                onlineCoop?.IsHost == true,
                () => SceneStartSend.TryConsumeToken(name));

            switch (action)
            {
                case ZoneStartAction.PassThrough:
                    CutsceneSyncPatches.RecordZoneScriptStart(name);
                    return true;
                case ZoneStartAction.Run:
                    if (online)
                        StoryCatalogRuntime.ObserveFlowScriptStarted(name, "zone", remote: false);
                    CutsceneSyncPatches.RecordZoneScriptStart(name);
                    return true;
                default:
                    CutsceneSyncPatches.HoldLobbyHostStartForGuest(name, null);
                    if (e.environment_preset != null)
                        EnvironmentEngine.me.ApplyEnvironmentPreset(e.environment_preset);
                    return false;
            }
        }
    }
}
