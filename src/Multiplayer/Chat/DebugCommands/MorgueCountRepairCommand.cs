using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Gameplay;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum MorgueCountCommandAction
    {
        Status,
        Repair,
        Confirm,
        Cancel
    }

    internal static class MorgueCountCommandSyntax
    {
        private static readonly string[] Help =
        {
            "/morguecount [status] — show the stored shared morgue count; this does not scan corpses.",
            "/morguecount repair <actual-count> — prepare a host-only repair from your verified count.",
            "/morguecount confirm — confirm the pending repair within 60 seconds.",
            "/morguecount cancel — discard the pending repair.",
            "Count only unburied, nonworker bodies anywhere, including carried, stored, disconnected-player, and pending-cremation bodies. Exclude bodies already inserted into graves and zombies.",
            "Repair is manual and never saves automatically. Save normally after a confirmed change."
        };

        internal static bool TryParse(
            IReadOnlyList<string> args,
            out MorgueCountCommandAction action,
            out int count,
            out string error)
        {
            action = MorgueCountCommandAction.Status;
            count = 0;
            error = string.Empty;
            if (args == null || args.Count == 0 ||
                !string.Equals(
                    args[0]?.Trim().TrimStart('/'),
                    "morguecount",
                    StringComparison.OrdinalIgnoreCase))
            {
                error = "Usage: /morguecount [status|repair <actual-count>|confirm|cancel].";
                return false;
            }

            if (args.Count == 1 || Word(args[1], "status"))
            {
                if (args.Count > 2)
                {
                    error = "Usage: /morguecount [status|repair <actual-count>|confirm|cancel].";
                    return false;
                }
                action = MorgueCountCommandAction.Status;
                return true;
            }

            if (Word(args[1], "confirm") || Word(args[1], "cancel"))
            {
                if (args.Count != 2)
                {
                    error = Word(args[1], "confirm")
                        ? "Usage: /morguecount confirm"
                        : "Usage: /morguecount cancel";
                    return false;
                }
                action = Word(args[1], "confirm")
                    ? MorgueCountCommandAction.Confirm
                    : MorgueCountCommandAction.Cancel;
                return true;
            }

            if (Word(args[1], "repair"))
            {
                if (args.Count != 3 || !int.TryParse(
                        args[2],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out count))
                {
                    error = "Usage: /morguecount repair <whole-number 0..1000000>.";
                    return false;
                }
                if (count < 0 || count > 1000000)
                {
                    error = "The supplied count must be a whole number from 0 to 1000000.";
                    return false;
                }
                action = MorgueCountCommandAction.Repair;
                return true;
            }

            error = "Usage: /morguecount [status|repair <actual-count>|confirm|cancel].";
            return false;
        }

        internal static string[] GetHelpLines()
        {
            return (string[])Help.Clone();
        }

        internal static string[] GetCompletionCandidates(
            int argumentIndex,
            string partial)
        {
            if (argumentIndex != 1)
                return null;

            partial = (partial ?? string.Empty).ToLowerInvariant();
            string[] candidates = { "cancel", "confirm", "repair", "status" };
            var matches = new List<string>();
            for (int i = 0; i < candidates.Length; i++)
            {
                if (candidates[i].StartsWith(partial, StringComparison.Ordinal))
                    matches.Add(candidates[i]);
            }
            return matches.Count == 0 ? null : matches.ToArray();
        }

        private static bool Word(string value, string expected)
        {
            return string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class MorgueCountRepairGameAdapter : IMorgueCountRepairAdapter
    {
        private sealed class NativeBinding
        {
            public MainGame Game;
            public GameSave Save;
            public object Map;
            public object WorldRoot;
            public object WorldObjects;
            public WorldGameObject Player;
            public Item PlayerData;
            public GameRes PlayerParams;
            public BaseCharacterComponent Character;
            public OnlineCoopManager Online;
            public SteamLobbyManager Lobby;
            public SteamP2PManager Transport;
            public ActorOperationSessionBinding Session;
            public SteamIdCharacterHandle LocalHandle;
            public CharacterHandleContinuation LocalCharacter;
            public object NativeReadinessProof;
            public ulong ActorSteamId;
            public ulong LobbyId;
            public ulong SessionEpoch;
            public int ThreadId;
        }

        public double NowSeconds => UnityEngine.Time.realtimeSinceStartup;

        public bool TryCapture(
            out MorgueCountRepairContext context,
            out int currentCount,
            out string error)
        {
            context = null;
            currentCount = 0;
            error = string.Empty;

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject player = game?.player;
            Item playerData = player?.data;
            GameRes playerParams = playerData?.GetParams();
            BaseCharacterComponent character = game?.player_char;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!MainGame.game_started || game == null || save == null ||
                save.map == null || game.world_root == null ||
                WorldMap.objs == null || player == null || playerData == null ||
                playerParams == null || character == null ||
                !character.control_enabled ||
                !ReferenceEquals(player.components?.character, character) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                online == null || !online.IsOnlineCoopEnabled || !online.IsHost ||
                lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                transport == null)
            {
                error = "Only the authenticated host can inspect or repair the shared morgue count in a ready game.";
                return false;
            }

            if (!transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle,
                    out WorldGameObject resolvedPlayer,
                    out _) ||
                !ReferenceEquals(resolvedPlayer, player) ||
                handle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCapture(
                    handle,
                    out CharacterHandleContinuation continuation,
                    out _))
            {
                error = "Only the authenticated host can inspect or repair the shared morgue count in a ready game.";
                return false;
            }

            CSteamID lobbyId = lobby.CurrentLobbyID;
            if (lobbyId == CSteamID.Nil ||
                lobbyId.m_SteamID != session.LobbyId ||
                session.Epoch == 0UL ||
                session.LocalActorSteamId != SteamUser.GetSteamID().m_SteamID ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(
                    new CSteamID(session.LocalActorSteamId)) ||
                !online.TryCaptureCurrentNativeHostReadinessProof(
                    session,
                    out object nativeReadinessProof))
            {
                error = "The current host lobby session could not be authenticated.";
                return false;
            }

            var native = new NativeBinding
            {
                Game = game,
                Save = save,
                Map = save.map,
                WorldRoot = game.world_root,
                WorldObjects = WorldMap.objs,
                Player = player,
                PlayerData = playerData,
                PlayerParams = playerParams,
                Character = character,
                Online = online,
                Lobby = lobby,
                Transport = transport,
                Session = session,
                LocalHandle = handle,
                LocalCharacter = continuation,
                NativeReadinessProof = nativeReadinessProof,
                ActorSteamId = session.LocalActorSteamId,
                LobbyId = lobbyId.m_SteamID,
                SessionEpoch = session.Epoch,
                ThreadId = Thread.CurrentThread.ManagedThreadId
            };
            var candidate = new MorgueCountRepairContext(
                native,
                native.ActorSteamId,
                native.LobbyId,
                native.SessionEpoch,
                native.ThreadId,
                NowSeconds);

            if (!IsCurrent(candidate) || !TryReadCount(native, out currentCount) ||
                !IsCurrent(candidate))
            {
                currentCount = 0;
                error = "The current host world is loading, applying remote state, or no longer matches the captured character and session.";
                return false;
            }

            context = candidate;
            return true;
        }

        public bool IsCurrent(MorgueCountRepairContext context)
        {
            NativeBinding binding = context?.NativeBinding as NativeBinding;
            if (binding == null ||
                context.ActorSteamId != binding.ActorSteamId ||
                context.LobbyId != binding.LobbyId ||
                context.SessionEpoch != binding.SessionEpoch ||
                context.ThreadId != binding.ThreadId ||
                binding.ThreadId != Thread.CurrentThread.ManagedThreadId)
            {
                return false;
            }

            if (!SteamIdCharacterResolver.TryResume(
                    binding.LocalCharacter,
                    out SteamIdCharacterHandle handle,
                    out _) ||
                handle.SteamId != binding.ActorSteamId ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out WorldGameObject resolved,
                    out _) ||
                !ReferenceEquals(resolved, binding.Player) ||
                SteamUser.GetSteamID().m_SteamID != binding.ActorSteamId ||
                !binding.Online.IsCurrentNativeHostStateReady(binding.Session) ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(
                    new CSteamID(binding.ActorSteamId)) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out WorldGameObject revalidatedPlayer,
                    out _) ||
                !ReferenceEquals(revalidatedPlayer, binding.Player))
            {
                return false;
            }

            // TryResolveLocalWorldObject performs another native Steam identity
            // read. Revalidate the exact admission only after that final
            // callback-capable query, then immediately enter the passive tail.
            if (!SteamIdCharacterResolver.TryResume(
                    binding.LocalCharacter,
                    out SteamIdCharacterHandle finalHandle,
                    out _) ||
                !ReferenceEquals(finalHandle, handle) ||
                finalHandle.SteamId != binding.ActorSteamId)
            {
                return false;
            }

            // All native/character/readiness queries above can invoke callbacks.
            // This tail only checks captured references and the already captured
            // passive readiness token before permitting a count read or write.
            return HasFinalPassiveState(binding);
        }

        public int ReadCurrentCount(MorgueCountRepairContext context)
        {
            if (!IsCurrent(context) ||
                !TryReadCount(
                    (NativeBinding)context.NativeBinding,
                    out int count))
            {
                throw new InvalidOperationException(
                    "The captured morgue count binding is no longer current.");
            }
            return count;
        }

        public void AddCountDelta(
            MorgueCountRepairContext context,
            int expectedOldCount,
            int desiredCount)
        {
            NativeBinding binding = context?.NativeBinding as NativeBinding;
            if (!IsCurrent(context) ||
                !TryCreatePrimitiveWritePermit(
                    context,
                    binding,
                    expectedOldCount,
                    desiredCount,
                    out PlayerParamSyncPatches.MorgueCountRepairPrimitiveWritePermitScope permit))
            {
                throw new InvalidOperationException(
                    "The captured morgue count binding is no longer current.");
            }

            using (permit)
            {
                binding.PlayerParams.Add(
                    MorgueCountRepairOperation.CounterKey,
                    desiredCount - expectedOldCount);
            }
        }

        private static bool TryCreatePrimitiveWritePermit(
            MorgueCountRepairContext context,
            NativeBinding binding,
            int expectedOldCount,
            int desiredCount,
            out PlayerParamSyncPatches.MorgueCountRepairPrimitiveWritePermitScope permit)
        {
            permit = null;
            if (binding == null || context == null ||
                !ReferenceEquals(context.NativeBinding, binding) ||
                context.ActorSteamId != binding.ActorSteamId ||
                context.LobbyId != binding.LobbyId ||
                context.SessionEpoch != binding.SessionEpoch ||
                context.ThreadId != binding.ThreadId ||
                binding.ThreadId != Thread.CurrentThread.ManagedThreadId ||
                !MorgueCountRepairOperation.IsValidCount(expectedOldCount) ||
                !MorgueCountRepairOperation.IsValidCount(desiredCount) ||
                !TryReadCount(binding, out int currentCount) ||
                currentCount != expectedOldCount ||
                !HasFinalPassiveState(binding))
            {
                return false;
            }

            return PlayerParamSyncPatches.TryBeginMorgueCountRepairPrimitiveWrite(
                binding.PlayerParams,
                MorgueCountRepairOperation.CounterKey,
                expectedOldCount,
                desiredCount,
                () => TryReadCount(binding, out int currentCount) &&
                    currentCount == expectedOldCount &&
                    HasFinalPassiveState(binding),
                out permit);
        }

        private static bool TryReadCount(
            NativeBinding binding,
            out int currentCount)
        {
            currentCount = 0;
            StateOwnershipRule rule = StateOwnershipPolicy
                .ClassifyPlayerGameResParameter(
                    MorgueCountRepairOperation.CounterKey);
            if (rule.Ownership != StateOwnershipKind.Campaign ||
                rule.Merge != StateMergeRule.CampaignRevision ||
                !StateOwnershipPolicy.TryGetPlayerGameResValueDomain(
                    MorgueCountRepairOperation.CounterKey,
                    out StateValueDomain domain) ||
                domain.Kind != StateValueDomainKind.IntegerCounter ||
                domain.Minimum != 0f || domain.Maximum != 1000000f ||
                !PlayerGameResJsonBoundary.EnsureCoverage())
            {
                return false;
            }

            if (binding?.PlayerParams == null ||
                !PlayerParamSyncPatches.TryReadRawGameResValue(
                    binding.PlayerParams,
                    MorgueCountRepairOperation.CounterKey,
                    out float value))
            {
                return false;
            }

            if (!MorgueCountRepairOperation.IsValidCount(value))
                return false;

            currentCount = (int)value;
            return true;
        }

        private static bool HasFinalPassiveState(NativeBinding binding)
        {
            return !SyncBehaviour.GlobalRemoteApplyActive &&
                MainGame.game_started &&
                ReferenceEquals(MainGame.me, binding.Game) &&
                ReferenceEquals(binding.Game.save, binding.Save) &&
                ReferenceEquals(binding.Save.map, binding.Map) &&
                ReferenceEquals(binding.Game.world_root, binding.WorldRoot) &&
                ReferenceEquals(WorldMap.objs, binding.WorldObjects) &&
                ReferenceEquals(binding.Game.player, binding.Player) &&
                ReferenceEquals(binding.Player.data, binding.PlayerData) &&
                ReferenceEquals(
                    LivePersonalMutationAuthority.ReadParams(binding.PlayerData),
                    binding.PlayerParams) &&
                ReferenceEquals(binding.Game.player_char, binding.Character) &&
                ReferenceEquals(binding.Player.components?.character, binding.Character) &&
                binding.Character.control_enabled &&
                ReferenceEquals(OnlineCoopManager.Instance, binding.Online) &&
                binding.Online.IsOnlineCoopEnabled && binding.Online.IsHost &&
                ReferenceEquals(SteamLobbyManager.Instance, binding.Lobby) &&
                binding.Lobby.IsInLobby && binding.Lobby.IsHost &&
                binding.Lobby.CurrentLobbyID.m_SteamID == binding.LobbyId &&
                ReferenceEquals(SteamP2PManager.Instance, binding.Transport) &&
                binding.Session.Role == ActorOperationSessionRole.Host &&
                binding.Session.LocalActorSteamId == binding.ActorSteamId &&
                binding.Session.HostSteamId == binding.ActorSteamId &&
                binding.Session.LobbyId == binding.LobbyId &&
                binding.Session.Epoch == binding.SessionEpoch &&
                SteamIdCharacterResolver.TryResume(
                    binding.LocalCharacter,
                    out SteamIdCharacterHandle resumedHandle,
                    out _) &&
                ReferenceEquals(resumedHandle, binding.LocalHandle) &&
                resumedHandle.SteamId == binding.ActorSteamId &&
                binding.Transport.IsStateReceiverSessionBound(binding.Session) &&
                binding.Online.IsCurrentNativeHostReadinessProof(
                    binding.Session,
                    binding.NativeReadinessProof) &&
                GameLoadSync.Instance?.IsWaitingForSync != true &&
                !LoadingGUI.is_shown &&
                PlayerParitySync.Instance?.IsApplyingSynchronizedCampaignState != true;
        }
    }

    public static partial class DebugChatCommands
    {
        private static readonly MorgueCountRepairOperation MorgueCountRepair =
            new MorgueCountRepairOperation();
        private static readonly MorgueCountRepairGameAdapter MorgueCountAdapter =
            new MorgueCountRepairGameAdapter();

        private static void ExecuteMorgueCountCommand(
            List<string> args,
            Action<string> respond)
        {
            if (!MorgueCountCommandSyntax.TryParse(
                    args,
                    out MorgueCountCommandAction action,
                    out int count,
                    out string error))
            {
                respond(error);
                return;
            }

            switch (action)
            {
                case MorgueCountCommandAction.Status:
                    if (!MorgueCountRepair.TryReadStatus(
                            MorgueCountAdapter,
                            out int current,
                            out error))
                    {
                        respond(error);
                        return;
                    }
                    respond(
                        $"Stored shared morgue count: {current}. Status does not scan or verify corpse locations.");
                    return;

                case MorgueCountCommandAction.Repair:
                    if (!MorgueCountRepair.TryPropose(
                            MorgueCountAdapter,
                            count,
                            out int oldCount,
                            out error))
                    {
                        respond(error);
                        return;
                    }
                    respond(
                        $"Proposed shared morgue count {oldCount} -> {count}. Verify the actual count, then use /morguecount confirm within 60 seconds or /morguecount cancel.");
                    return;

                case MorgueCountCommandAction.Confirm:
                    MorgueCountRepairConfirmation result = MorgueCountRepair.Confirm(
                        MorgueCountAdapter,
                        out int previous,
                        out int desired,
                        out error);
                    if (result == MorgueCountRepairConfirmation.Applied)
                    {
                        respond(
                            $"Set shared morgue count {previous} -> {desired}. Save normally to persist the change.");
                    }
                    else
                    {
                        respond(error);
                    }
                    return;

                case MorgueCountCommandAction.Cancel:
                    respond(MorgueCountRepair.Cancel()
                        ? "Cancelled the pending morgue count repair."
                        : "There is no pending morgue count repair.");
                    return;
            }
        }

        private static string[] CompleteMorgueCountCommand(
            CompletionContext context)
        {
            return MorgueCountCommandSyntax.GetCompletionCandidates(
                context.ArgumentIndex,
                context.Partial);
        }
    }
}
