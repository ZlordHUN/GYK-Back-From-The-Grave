using HarmonyLib;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Serves Steam's lobby-member, lobby-owner and local-ID reads from
    /// <see cref="SteamFrameCache"/>, so the many per-packet checks share one
    /// Steam query per frame instead of crossing into the Steam client on every
    /// call. Each prefix falls through to Steam when the cache cannot answer:
    /// off the main thread, while the cache refreshes itself, or for an index
    /// outside the current snapshot. Steam's callback dispatch clears the
    /// snapshot before and after it runs, so callback handlers and everything
    /// after them read Steam's state as of that dispatch.
    /// </summary>
    [HarmonyPatch]
    internal static class SteamFrameCachePatches
    {
        [HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.GetNumLobbyMembers))]
        [HarmonyPrefix]
        private static bool GetNumLobbyMembersPrefix(CSteamID __0, ref int __result) =>
            !SteamFrameCache.TryGetLobbyMemberCount(__0, out __result);

        [HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.GetLobbyMemberByIndex))]
        [HarmonyPrefix]
        private static bool GetLobbyMemberByIndexPrefix(CSteamID __0, int __1, ref CSteamID __result) =>
            !SteamFrameCache.TryGetLobbyMemberByIndex(__0, __1, out __result);

        [HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.GetLobbyOwner))]
        [HarmonyPrefix]
        private static bool GetLobbyOwnerPrefix(CSteamID __0, ref CSteamID __result) =>
            !SteamFrameCache.TryGetLobbyOwner(__0, out __result);

        [HarmonyPatch(typeof(SteamUser), nameof(SteamUser.GetSteamID))]
        [HarmonyPrefix]
        private static bool GetSteamIDPrefix(ref CSteamID __result) =>
            !SteamFrameCache.TryGetLocalSteamId(out __result);

        [HarmonyPatch(typeof(SteamAPI), nameof(SteamAPI.RunCallbacks))]
        [HarmonyPrefix]
        private static void RunCallbacksPrefix() => SteamFrameCache.InvalidateAll();

        [HarmonyPatch(typeof(SteamAPI), nameof(SteamAPI.RunCallbacks))]
        [HarmonyPostfix]
        private static void RunCallbacksPostfix() => SteamFrameCache.InvalidateAll();
    }
}
