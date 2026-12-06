using System;
using HarmonyLib;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class NpcInteractionSyncPatches
    {
        private sealed class LocalDialogueStartReceipt
        {
            internal WorldGameObject Npc, Player;
            internal GameSave Save;
        }

        private static LocalDialogueStartReceipt pendingLocalDialogueStart;
        private static bool observedNpcDialogueEnded;
        private static bool localNpcDialogueEnded;

        private static void ResetNpcDialoguePresentationPolicy()
        {
            pendingLocalDialogueStart = null;
            observedNpcDialogueEnded = false;
            localNpcDialogueEnded = false;
        }

        internal static bool IsStandaloneNativeNpcInteraction(WorldGameObject npc)
        {
            if (npc?.obj_def == null || !npc.obj_def.IsNPC() ||
                !string.Equals(npc.obj_id, "npc_bishop", StringComparison.Ordinal) ||
                npc.GetParamInt("on_the_way_now") < 1)
                return false;

            // Match WorldGameObject.Interact's exact event selection. A stationary
            // NPC with queued events must still run the legitimate queued intro.
            return npc.components?.character?.anim_state == CharAnimState.Walking ||
                   npc.custom_interaction_events?.Count == 0;
        }

        private static void RecordLocalDialogueStart(WorldGameObject npc, WorldGameObject player)
        {
            localNpcDialogueEnded = false;
            pendingLocalDialogueStart = new LocalDialogueStartReceipt
                { Npc = npc, Player = player, Save = MainGame.me?.save };
        }

        // Another Harmony prefix may suppress native execution after our admission.
        // Do not turn that skipped call into a successful outer dialogue start.
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.Interact))]
        [HarmonyPostfix]
        public static void Interact_DialogueStartPostfix(bool __runOriginal)
        {
            if (!__runOriginal) pendingLocalDialogueStart = null;
        }

        internal static bool ShouldSuppressPendingDialogueStart(WorldGameObject target)
        {
            LocalDialogueStartReceipt receipt = pendingLocalDialogueStart;
            pendingLocalDialogueStart = null;
            return receipt == null || target == null || receipt.Save == null ||
                   !ReferenceEquals(receipt.Npc, target) ||
                   !ReferenceEquals(receipt.Player, MainGame.me?.player) ||
                   !ReferenceEquals(receipt.Save, MainGame.me?.save) ||
                   !isLocalNpcInteractionActive;
        }

        // Puppet authority outlives dialogue while Donkey walks away. Only its
        // still-live presentation can block a new cinematic; its visual tail must
        // not prevent the next player from starting Gerry's mortuary cutscene.
        internal static bool HasRemoteNpcDialoguePresentation() =>
            !observedNpcDialogueEnded && HasRemoteNpcVisualAuthority();

        internal static bool HasLocalNpcDialoguePresentation() =>
            isLocalNpcInteractionActive && !localNpcDialogueEnded &&
            localCompletionRequestedAt <= 0f;

        private static bool TryCloseLocalNpcDialoguePresentation()
        {
            if (localNpcDialogueEnded) return false;
            localNpcDialogueEnded = true;
            return true;
        }

        internal static void NotifyObservedNpcInteractionEnded(CSteamID senderID)
        {
            if (observedNpcInteractionSender == CSteamID.Nil ||
                observedNpcInteractionSender != senderID)
                return;

            observedNpcDialogueEnded = true;
            // End only this input acquisition. Keep the exact actor and visual
            // epoch until its final pose; duplicate end calls remain idempotent.
            CutsceneSyncPatches.ReleaseObservedControlLease(
                observedNpcInteractionControlLease);
        }
    }
}
