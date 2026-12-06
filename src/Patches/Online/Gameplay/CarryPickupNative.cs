using System;
using System.Reflection;
using HarmonyLib;
using GraveyardKeeperCoop.LocalCoop;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Mod-only native glue for Phase D decision 76. An online member's
    /// overhead carry press is held and asks the host for a drop claim. The
    /// game's own carry (BaseCharacterComponent.TryOtherInteractions) runs once
    /// for a granted claim, under a bypass permit that only this class issues.
    /// The permit names one character and the drop it is carrying.
    /// </summary>
    internal static class CarryPickupNative
    {
        private static readonly MethodInfo NativeTryOtherInteractions =
            AccessTools.Method(typeof(BaseCharacterComponent), "TryOtherInteractions", Type.EmptyTypes);

        private static BaseCharacterComponent permitCharacter;
        private static DropResGameObject permitDrop;

        /// <summary>
        /// Decides a carry press that the native method is about to handle.
        /// Returns true when the press is held, so the native carry must not
        /// run. Offline, host and local split-screen presses return false.
        /// </summary>
        internal static bool TryHoldCarryPress(BaseCharacterComponent character, DropResGameObject drop)
        {
            GraveyardKeeperCoop.Multiplayer.CombatSync sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (character?.wgo == null || drop == null || sync == null) return false;
            GraveyardKeeperCoop.Multiplayer.CombatSync.BindCarryAwardRunner(RunAcceptedCarry);
            bool localCoop = LocalCoopManager.Instance?.IsLocalCoopEnabled == true;
            GraveyardKeeperCoop.Multiplayer.CarryPressAction action = sync.BeginCarryPress(
                character.wgo,
                drop,
                GraveyardKeeperCoop.Multiplayer.CombatSync.IsCarryClassItem(drop.res?.id),
                localCoop);
            return action != GraveyardKeeperCoop.Multiplayer.CarryPressAction.Native;
        }

        /// <summary>
        /// The native carry's own press is allowed through once, for the
        /// accepted grant that issued the permit. The permit is consumed here.
        /// </summary>
        internal static bool TryConsumeAcceptedCarry(BaseCharacterComponent character, DropResGameObject drop)
        {
            if (permitCharacter == null || !ReferenceEquals(permitCharacter, character) ||
                !ReferenceEquals(permitDrop, drop) ||
                !ReferenceEquals(DropResGameObject.currently_higlighted_obj, drop))
                return false;
            permitCharacter = null;
            permitDrop = null;
            return true;
        }

        // Runs the native carry once for the granted drop. The drop must still be the one
        // the character highlights, or nothing runs and the grant is declined.
        private static bool RunAcceptedCarry(DropResGameObject drop, WorldGameObject player)
        {
            BaseCharacterComponent character = player?.components?.character;
            if (character == null || drop == null || permitCharacter != null || NativeTryOtherInteractions == null ||
                !ReferenceEquals(DropResGameObject.currently_higlighted_obj, drop))
                return false;
            permitCharacter = character;
            permitDrop = drop;
            bool carried = false;
            try
            {
                carried = NativeTryOtherInteractions.Invoke(character, null) is bool result && result;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CombatSync] Carry claim could not run the native carry: " + ex.Message);
            }
            finally
            {
                permitCharacter = null;
                permitDrop = null;
            }
            return carried;
        }
    }
}
