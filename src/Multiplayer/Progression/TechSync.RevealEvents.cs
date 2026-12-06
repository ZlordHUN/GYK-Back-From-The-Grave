using System;
using System.Collections.Generic;
using System.Text;
using Steamworks;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync
    {
        private const int MaximumPresentedRemoteUnlocks = 128;
        private const int MaximumTechnologyEventIdLength = 1024;
        private GameSave presentedRemoteUnlockSave;
        private readonly List<string> presentedRemoteUnlocks = new List<string>();

        // Presentation history suppresses only a later redundant unlock popup,
        // never its state application. It is bounded and belongs to this save
        // and enabled presentation lifetime, not a durable operation ledger.
        private bool HasPresentedRemoteUnlock(GameSave save, string techId) =>
            ReferenceEquals(presentedRemoteUnlockSave, save) && presentedRemoteUnlocks.Contains(techId);

        private void RememberPresentedRemoteUnlock(GameSave save, string techId)
        {
            if (!ReferenceEquals(presentedRemoteUnlockSave, save))
            {
                presentedRemoteUnlocks.Clear();
                presentedRemoteUnlockSave = save;
            }
            presentedRemoteUnlocks.Remove(techId);
            if (presentedRemoteUnlocks.Count == MaximumPresentedRemoteUnlocks)
                presentedRemoteUnlocks.RemoveAt(0);
            presentedRemoteUnlocks.Add(techId);
        }

        private void ResetPresentedRemoteUnlocks()
        {
            presentedRemoteUnlocks.Clear();
            presentedRemoteUnlockSave = null;
        }

        internal void BroadcastTechReveal(GameSave save, string techId)
        {
            if (applyingUnlockEvent || !IsSyncEnabled || !IsOnline ||
                save == null || !ReferenceEquals(MainGame.me?.save, save) ||
                !IsTechnologyEventId(techId)) return;
            var tech = GameBalance.me?.GetDataOrNull<TechDefinition>(techId);
            if (tech == null || !tech.hidden || save.revealed_techs?.Contains(techId) != true ||
                (tech.invisible && save.visible_techs?.Contains(techId) != true) ||
                !ReferenceEquals(MainGame.me?.save, save)) return;
            SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                Encoding.UTF8.GetBytes(TechRevealPrefix + techId));
        }

        // Whether a member's native unlock of a technology it already holds
        // must skip ApplyTech. Unlocked technologies are campaign state the
        // host decides (StateOwnershipPolicy), so a member only checks its own
        // held copy. The host never skips.
        internal bool ShouldSkipHeldTechOnMember(GameSave save, string techId)
        {
            if (save == null || IsHost || !IsSyncEnabled || !IsOnline ||
                !IsTechnologyEventId(techId) || !ReferenceEquals(MainGame.me?.save, save))
                return false;
            return save.unlocked_techs?.Contains(techId) == true;
        }

        private void HandleTechRevealEvent(CSteamID sender, string techId)
        {
            var save = MainGame.me?.save;
            if (save == null || !IsTechnologyEventId(techId)) return;
            // A member applies a committed reveal only from the authoritative
            // host. The host applies a member's reveal from an expected peer
            // (the receiver checked that), and the next host snapshot carries it.
            if (!IsHost && !IsAuthoritativeHost(sender)) return;
            var tech = GameBalance.me?.GetDataOrNull<TechDefinition>(techId);
            if (tech == null || !tech.hidden || save.revealed_techs == null ||
                save.visible_techs == null || !ReferenceEquals(MainGame.me?.save, save)) return;
            if (save.revealed_techs.Contains(techId) &&
                (!tech.invisible || save.visible_techs.Contains(techId))) return;

            bool wasApplying = applyingUnlockEvent;
            applyingUnlockEvent = true;
            try
            {
                // Native reveal changes only reveal/visibility memberships; it
                // does not unlock recipes/perks, charge the actor or ApplyTech.
                save.RevealHiddenTech(techId);
            }
            finally { applyingUnlockEvent = wasApplying; }
            // No popup, craft traversal or Flow replay for a committed reveal.
            RefreshOpenTechTree(save);
        }

        private void RefreshOpenTechTree(GameSave save)
        {
            if (save == null || !ReferenceEquals(MainGame.me?.save, save)) return;
            var tree = GUIElements.me?.tech_tree;
            if (tree == null || !tree.is_shown) return;
            try
            {
                // An observer may have navigated here before confirmation
                // reached the owner. Redraw the current branch, never OpenTech
                // (which would select a different tab/branch or open closed UI).
                tree.Draw();
                if (BaseGUI.for_gamepad && ReferenceEquals(MainGame.me?.save, save) &&
                    ReferenceEquals(GUIElements.me?.tech_tree, tree) && tree.is_shown)
                {
                    var navigation = tree.gamepad_controller;
                    // Draw rebuilds the native items. Refresh navigation too,
                    // but never enable or focus a controller behind another UI.
                    navigation?.ReinitItems(navigation.is_enabled &&
                        ReferenceEquals(GamepadNavigationController.current, navigation));
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} Could not refresh the open technology tree: {ex.Message}");
            }
        }

        private static bool IsTechnologyEventId(string techId) =>
            !string.IsNullOrEmpty(techId) && techId.Length <= MaximumTechnologyEventIdLength;
    }
}
