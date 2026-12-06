using System;
using System.Runtime.CompilerServices;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The end of a guest's run of a reviewed object graph (decision 116, note GG, slice s-body3b). A reviewed object's attached
    /// script (body_spawn on body_spawn_o) is recorded with its object when it starts. When that copy terminates (CustomFlowScript.TerminateMe,
    /// the one end every script reaches), the guest closes the object's token and tells the host, which releases the runner's token. The
    /// record is kept per script instance, so a copy started in a synced context is covered as well. Nothing is sent for any other script.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneObjectGraphCopyPatches
    {
        private sealed class Copy
        {
            internal Copy(long uniqueId, byte[] startNonce)
            {
                UniqueId = uniqueId;
                StartNonce = (byte[])startNonce.Clone();
            }

            internal readonly long UniqueId;
            internal readonly byte[] StartNonce;
        }

        // The exact native attach instance and the token minted for that start. A weak key keeps a finished copy collectable.
        private static readonly ConditionalWeakTable<CustomFlowScript, Copy> copies = new ConditionalWeakTable<CustomFlowScript, Copy>();

        internal static void Bind(CustomFlowScript source, long uniqueId, byte[] startNonce)
        {
            if (source == null || uniqueId <= 0L || !SceneWriteGuestTokens.IsNonce(startNonce)) return;
            string key = SceneObjectGraphs.KeyOf(SceneObjectGraphs.BodySpawnScene, uniqueId);
            if (!SceneWriteGuestLive.TokenTable.TryGet(key, out SceneWriteGuestToken token) ||
                token.Source != SceneWriteTokenSource.OpenStart ||
                !SceneWriteGuestTokens.SameBytes(token.Nonce, startNonce))
                return;
            copies.Remove(source);
            copies.Add(source, new Copy(uniqueId, startNonce));
        }

        [HarmonyPatch(typeof(CustomFlowScript), nameof(CustomFlowScript.TerminateMe))]
        [HarmonyPostfix]
        public static void TerminateMe_ObjectGraphPostfix(CustomFlowScript __instance)
        {
            if (__instance == null || !copies.TryGetValue(__instance, out Copy copy))
                return;
            copies.Remove(__instance);
            Vector3 at = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            string zone = MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
            SceneStartSend.TryReleaseObjectGraph(copy.UniqueId, copy.StartNonce, at.x, at.y, at.z, zone);
        }
    }
}
