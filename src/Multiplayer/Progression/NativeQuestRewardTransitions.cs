using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Two native one-time quest rewards encode campaign transitions as addition.
    /// A host checkpoint may install their result before an observer's queued
    /// native completion runs. Make these exact transitions idempotent at the
    /// producer, before AddToParams publishes parity; other rewards stay native.
    /// </summary>
    internal static class NativeQuestRewardTransitions
    {
        [ThreadStatic] private static CompletionScope current;

        internal sealed class CompletionScope : IDisposable
        {
            internal CompletionScope Parent;
            internal MainGame Game;
            internal GameSave Save;
            internal QuestSystem Quests;
            internal QuestState State;
            internal QuestDefinition Definition;
            internal GameRes Reward;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal OnlineCoopManager Coop;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal CharacterHandleContinuation Character;
            internal string QuestId;
            internal string Key;
            internal float NativeDelta;
            internal float CompletedValue;
            internal bool PreviouslyCompleted;
            internal bool Captured;
            internal bool RewardClaimed;
            internal bool Disposed;

            public void Dispose()
            {
                if (Disposed) return;
                Disposed = true;
                // A malformed nesting must not expose an older live frame.
                current = ReferenceEquals(current, this) ? Parent : null;
            }
        }

        internal static CompletionScope BeginCompletion(
            QuestSystem quests, QuestState state)
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            MainGame game = MainGame.me;
            QuestDefinition definition = state?.definition;
            if (coop == null || !coop.IsOnlineCoopEnabled || game == null ||
                game.save == null || !ReferenceEquals(game.save.quests, quests) ||
                !TryGetTransition(definition, out string key,
                    out float nativeDelta, out float completedValue))
                return null;

            var frame = new CompletionScope
            {
                Parent = current,
                Game = game,
                Save = game.save,
                Quests = quests,
                State = state,
                Definition = definition,
                Reward = definition.rew_on_success_params,
                QuestId = definition.id,
                Key = key,
                NativeDelta = nativeDelta,
                CompletedValue = completedValue,
                // Capture BEFORE vanilla inserts the success into its list.
                PreviouslyCompleted = quests.IsQuestSucced(definition.id),
                Player = game.player,
                PlayerData = game.player?.data,
                Coop = coop,
                Transport = SteamP2PManager.Instance
            };
            current = frame;
            try
            {
                if (frame.Transport != null &&
                    frame.Transport.TryGetStateReceiverSession(out var session) &&
                    SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out var handle, out var player, out _) &&
                    handle.SteamId == session.LocalActorSteamId &&
                    ReferenceEquals(frame.Player, player) &&
                    SteamIdCharacterResolver.TryCapture(handle, out var character, out _))
                {
                    frame.Session = session;
                    frame.Character = character;
                    frame.Captured = IsCurrent(frame);
                }
                return frame;
            }
            catch
            {
                // Prefix __state has not been assigned if capture throws.
                frame.Dispose();
                throw;
            }
        }

        /// <returns>True when this scoped native reward has been handled.</returns>
        internal static bool TryApplyReward(
            QuestSystem quests, bool succeed, QuestDefinition definition)
        {
            CompletionScope frame = current;
            if (!succeed || frame == null || frame.Disposed ||
                !ReferenceEquals(frame.Quests, quests) ||
                (!ReferenceEquals(frame.Definition, definition) &&
                 !ReferenceEquals(frame.State.definition, definition)))
                return false;

            // Never redirect an old completion to a replacement save, account,
            // actor admission or quest definition. Its native caller may still
            // be unwinding after a callback changed the session.
            if (!frame.Captured || !IsCurrent(frame))
            {
                CoopMod.Logger.LogWarning("[QuestRewardTransition] Refused an " +
                    "unbound or stale native campaign reward: " + frame.QuestId);
                return true;
            }

            bool alreadyApplied = frame.RewardClaimed;
            frame.RewardClaimed = true;
            var reward = frame.Reward.Clone();
            // All callback-capable account/session queries have finished. Read
            // the value now, so a checkpoint delivered by one of those queries
            // cannot leave us with a precomputed, stale additive delta.
            float currentValue = frame.PlayerData.GetParam(frame.Key);
            if (float.IsNaN(currentValue) || float.IsInfinity(currentValue))
                return true;
            reward.Set(frame.Key,
                frame.PreviouslyCompleted || alreadyApplied
                    ? 0f : frame.CompletedValue - currentValue);

            // Use vanilla's wrapper so HP, energy, money and other entries keep
            // their normal cost/reward behavior. Do not edit GameBalance data.
            frame.Player.AddToParams(reward);
            return true;
        }

        private static bool IsCurrent(CompletionScope frame)
        {
            if (!ReferenceEquals(current, frame) || frame.Disposed ||
                !ReferenceEquals(MainGame.me, frame.Game) || frame.Game == null ||
                !ReferenceEquals(frame.Game.save, frame.Save) ||
                !ReferenceEquals(frame.Save.quests, frame.Quests) ||
                !ReferenceEquals(frame.State.definition, frame.Definition) ||
                !ReferenceEquals(frame.Definition.rew_on_success_params, frame.Reward) ||
                frame.Definition.id != frame.QuestId ||
                !frame.Definition.one_time_quest ||
                frame.Reward.Get(frame.Key) != frame.NativeDelta ||
                !ReferenceEquals(frame.Game.player, frame.Player) ||
                frame.Player == null ||
                !ReferenceEquals(frame.Player.data, frame.PlayerData) ||
                !ReferenceEquals(OnlineCoopManager.Instance, frame.Coop) ||
                !frame.Coop.IsOnlineCoopEnabled ||
                !ReferenceEquals(SteamP2PManager.Instance, frame.Transport) ||
                frame.Session == null ||
                !frame.Transport.IsStateReceiverSessionBound(frame.Session))
                return false;

            // Account validation can invoke platform code; finish with passive
            // owner/session checks after resolving the frozen admission.
            return SteamIdCharacterResolver.TryResume(frame.Character,
                       out var handle, out _) &&
                   handle.SteamId == frame.Session.LocalActorSteamId &&
                   SteamIdCharacterResolver.TryResolveLocalWorldObject(handle,
                       out var player, out _) &&
                   ReferenceEquals(player, frame.Player) &&
                   ReferenceEquals(current, frame) &&
                   ReferenceEquals(MainGame.me, frame.Game) &&
                   ReferenceEquals(frame.Game.save, frame.Save) &&
                   ReferenceEquals(frame.Save.quests, frame.Quests) &&
                   ReferenceEquals(frame.Game.player, frame.Player) &&
                   ReferenceEquals(frame.Player.data, frame.PlayerData) &&
                   ReferenceEquals(frame.State.definition, frame.Definition) &&
                   ReferenceEquals(frame.Definition.rew_on_success_params, frame.Reward) &&
                   frame.Definition.id == frame.QuestId &&
                   frame.Definition.one_time_quest &&
                   frame.Reward.Get(frame.Key) == frame.NativeDelta &&
                   ReferenceEquals(OnlineCoopManager.Instance, frame.Coop) &&
                   frame.Coop.IsOnlineCoopEnabled &&
                   ReferenceEquals(SteamP2PManager.Instance, frame.Transport) &&
                   frame.Transport.IsStateReceiverSessionBound(frame.Session) &&
                   SteamIdCharacterResolver.TryResume(frame.Character, out _, out _);
        }

        private static bool TryGetTransition(QuestDefinition definition,
            out string key, out float nativeDelta, out float completedValue)
        {
            key = null;
            nativeDelta = completedValue = 0f;
            if (definition == null || !definition.one_time_quest ||
                definition.rew_on_success_params == null)
                return false;
            switch (definition.id)
            {
                case "ghost_come_after_1st_burial":
                    key = "ghost_comes_2_home_after_1st_burial";
                    nativeDelta = completedValue = 1f;
                    break;
                case "skull_talk_after_burial":
                    key = "waiting_for_first_bureal";
                    nativeDelta = -1f;
                    break;
                default:
                    return false;
            }
            return definition.rew_on_success_params.Get(key) == nativeDelta;
        }
    }
}
