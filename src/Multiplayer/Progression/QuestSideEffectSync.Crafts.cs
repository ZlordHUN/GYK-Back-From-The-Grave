using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        private static int ApplyStoryCrafts(GameSave save, string[] unlockedCrafts,
            string[] completedOneTimeCrafts)
        {
            // A retired recipe is never re-unlocked by a repair (decision C13). Filter first, so the passive
            // prefilter and the apply below see the same list.
            unlockedCrafts = StoryRemovalGuard.FilterCrafts(unlockedCrafts);
            var game = MainGame.me;
            var coop = OnlineCoopManager.Instance;
            bool online = coop?.IsOnlineCoopEnabled == true;
            if (game == null || save == null || !ReferenceEquals(game.save, save) ||
                TechSync.Instance?.IsInstallingSnapshot == true ||
                !StoryCraftReconciliation.NeedsReconciliation(save, unlockedCrafts, completedOneTimeCrafts) ||
                !TryResolveLocalCampaignProjection(out var player) || player?.data == null) return 0;
            var personal = player.data;
            var transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = null;
            CharacterHandleContinuation character = null;
            if (online && (transport == null || !transport.TryGetStateReceiverSession(out session) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out var handle, out var resolved, out _) ||
                !ReferenceEquals(resolved, player) || handle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCapture(handle, out character, out _))) return 0;
            bool RootsCurrent() => ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, personal) &&
                ReferenceEquals(OnlineCoopManager.Instance, coop) && (coop?.IsOnlineCoopEnabled == true) == online &&
                TechSync.Instance?.IsInstallingSnapshot != true;
            bool Current()
            {
                if (!RootsCurrent()) return false;
                if (!online) return true;
                return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.IsStateReceiverSessionBound(session) &&
                    SteamIdCharacterResolver.TryResume(character, out var current, out _) &&
                    current.SteamId == session.LocalActorSteamId &&
                    SteamIdCharacterResolver.TryResolveLocalWorldObject(current, out var resolved, out _) &&
                    ReferenceEquals(resolved, player) && RootsCurrent() &&
                    transport.IsStateReceiverSessionBound(session) &&
                    SteamIdCharacterResolver.TryResume(character, out _, out _);
            }
            return StoryCraftReconciliation.Apply(save, unlockedCrafts, completedOneTimeCrafts, Current);
        }
    }
}
