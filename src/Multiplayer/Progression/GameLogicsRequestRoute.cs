using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side and the host's live seams of <c>gamelogics.request:v1</c>.
    /// A member of an online session with sync enabled hands the three timer
    /// calls (BlackList, ForceExecute, ForceExecuteCond) to the host here. The
    /// host applies an accepted request once, through the native calls, and the
    /// host's own postfixes publish the result to members.
    /// </summary>
    internal static class GameLogicsRequestRoute
    {
        private sealed class ForceExecutionRouteContext
        {
            internal MainGame Game;
            internal GameSave Save;
            internal GameLogics Target;
            internal OnlineCoopManager Online;
            internal TechSync Sync;
            internal SteamLobbyManager Lobby;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal HostCommandClientSender Sender;
            internal bool OnlineEnabled;
            internal bool SoloHostProjection;
            internal bool SyncEnabled;
            internal bool Host;
            internal bool RequiresSender;
        }

        private static readonly FieldInfo LogicsField = typeof(GameLogics)
            .GetField("_logics", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private static readonly FieldInfo LogicIdField = typeof(LogicData)
            .GetField("id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);

        /// <summary>
        /// Whether this peer hands the calls to the host. Offline play, the
        /// host and a state without an active synced session keep the native call.
        /// </summary>
        internal static bool RoutesHere()
        {
            TechSync sync = TechSync.Instance;
            GraveyardKeeperCoop.Network.OnlineCoopManager online = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            return sync != null && online != null && GameLogicsRequestPolicy.RoutesToHost(
                online.IsOnlineCoopEnabled, sync.IsSyncEnabledForRouting, online.IsHost);
        }

        /// <summary>
        /// Connected calls require the exact current save and an authenticated
        /// application session. Offline calls preserve vanilla execution, even
        /// before save setup is complete. A synchronized member receives a
        /// captured route admission; an online host or explicitly sync-disabled
        /// session keeps the native call.
        /// </summary>
        internal static GameLogicsNativeCallAdmission ClassifyForceExecution(
            GameLogics target)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool onlineEnabled = online?.IsOnlineCoopEnabled == true;
            if (!onlineEnabled)
            {
                // If the co-op service is missing/retired while a lobby or its
                // transport still owns an application session, do not treat that
                // uncertain online boundary as ordinary single-player.
                if (!HasActiveSessionEvidence())
                    // Offline native behavior also occurs during save setup,
                    // before game_started and before GameSave.game_logics is installed.
                    return new GameLogicsNativeCallAdmission(
                        GameLogicsNativeCallDisposition.RunNative);

                // A host alone in a live lobby is deliberately represented as
                // a solo projection with online co-op disabled. Permit only
                // that exact host projection to keep the original native call;
                // a guest or a transition with a live transport remains closed.
                if (online == null || !online.IsHost ||
                    !online.IsSoloHostProjectionActive)
                    return new GameLogicsNativeCallAdmission(
                        GameLogicsNativeCallDisposition.Refuse);
            }

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            if (!IsCurrentForceExecutionTarget(game, save, target))
                return new GameLogicsNativeCallAdmission(
                    GameLogicsNativeCallDisposition.Refuse);

            TechSync sync = TechSync.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            bool soloHostProjection = !onlineEnabled;
            if ((sync == null && !soloHostProjection) || lobby == null || transport == null ||
                !SteamManager.Initialized || !lobby.IsInLobby)
                return new GameLogicsNativeCallAdmission(
                    GameLogicsNativeCallDisposition.Refuse);

            ActorOperationSessionBinding session =
                transport.WorldEntryAdmissionSession;
            bool host = online.IsHost;
            bool syncEnabled = sync?.IsSyncEnabledForRouting == true;
            bool requiresSender = syncEnabled && !host;
            var context = new ForceExecutionRouteContext
            {
                Game = game,
                Save = save,
                Target = target,
                Online = online,
                Sync = sync,
                Lobby = lobby,
                Transport = transport,
                Session = session,
                Sender = requiresSender ? HostCommandClientSender.Current : null,
                OnlineEnabled = onlineEnabled,
                SoloHostProjection = soloHostProjection,
                SyncEnabled = sync?.IsSyncEnabledForRouting == true,
                Host = host,
                RequiresSender = requiresSender
            };

            // Reject stale roots and a missing member sender before invoking the
            // callback-capable transport authority check. That established
            // check authenticates this exact captured actor/session once.
            if (!IsPassiveForceExecutionContextCurrent(context) ||
                !transport.IsCurrentWorldEntryAdmissionSession(session))
                return new GameLogicsNativeCallAdmission(
                    GameLogicsNativeCallDisposition.Refuse);

            GameLogicsNativeCallDisposition disposition =
                GameLogicsNativeCallPolicy.Decide(true,
                    sync != null || soloHostProjection,
                    context.SyncEnabled, host,
                    () => IsCurrentForceExecutionTarget(game, save, target),
                    () => IsPassiveForceExecutionContextCurrent(context));
            return new GameLogicsNativeCallAdmission(disposition,
                disposition == GameLogicsNativeCallDisposition.RouteToHost
                    ? context
                    : null);
        }

        private static bool IsCurrentForceExecutionTarget(MainGame game,
            GameSave save, GameLogics target) => MainGame.game_started &&
                game != null && save != null && target != null &&
                ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) &&
                ReferenceEquals(save.game_logics, target);

        private static bool HasActiveSessionEvidence()
        {
            SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            return lobby?.IsInLobby == true ||
                transport?.WorldEntryAdmissionSession != null;
        }

        private static bool IsPassiveForceExecutionContextCurrent(
            ForceExecutionRouteContext context)
        {
            if (context == null || context.Online == null ||
                (!context.SoloHostProjection && context.Sync == null) ||
                context.Lobby == null || context.Transport == null ||
                context.Session == null ||
                !IsCurrentForceExecutionTarget(context.Game, context.Save,
                    context.Target) ||
                !SteamManager.Initialized ||
                !ReferenceEquals(OnlineCoopManager.Instance, context.Online) ||
                context.Online.IsOnlineCoopEnabled != context.OnlineEnabled ||
                context.Online.IsHost != context.Host ||
                !context.OnlineEnabled && (!context.SoloHostProjection ||
                    !context.Online.IsSoloHostProjectionActive) ||
                !ReferenceEquals(SteamLobbyManager.ExistingInstance,
                    context.Lobby) || !context.Lobby.IsInLobby ||
                context.Lobby.CurrentLobbyID.m_SteamID !=
                    context.Session.LobbyId ||
                !ReferenceEquals(SteamP2PManager.ExistingInstance,
                    context.Transport) ||
                !ReferenceEquals(context.Transport.WorldEntryAdmissionSession,
                    context.Session) || context.Session.Epoch == 0UL ||
                context.Session.LocalActorSteamId == 0UL ||
                context.Session.HostSteamId == 0UL ||
                context.Host && context.Session.LocalActorSteamId !=
                    context.Session.HostSteamId ||
                context.Session.Role != (context.Host
                    ? ActorOperationSessionRole.Host
                    : ActorOperationSessionRole.Client))
                return false;

            if (context.Sync != null)
            {
                if (!ReferenceEquals(TechSync.Instance, context.Sync) ||
                    context.Sync.IsSyncEnabledForRouting != context.SyncEnabled)
                    return false;
            }
            else if (context.OnlineEnabled)
            {
                return false;
            }

            if (!context.RequiresSender) return true;
            HostCommandClientSender sender = context.Sender;
            return sender != null && !sender.IsClosed &&
                ReferenceEquals(HostCommandClientSender.Current, sender) &&
                sender.SessionEpoch == context.Session.Epoch &&
                sender.ActorSteamId == context.Session.LocalActorSteamId &&
                sender.HostSteamId == context.Session.HostSteamId;
        }

        /// <summary>The three routed calls. Each one leaves the native call's result at false on a member.</summary>
        internal static void HandOffBlackList(string logicId)
        {
            HandOff(GameLogicsRequestKind.BlackList, logicId);
        }

        internal static void HandOffForceExecute(string logicId,
            GameLogicsNativeCallAdmission admission)
        {
            HandOffForceExecution(GameLogicsRequestKind.ForceExecute, logicId,
                admission);
        }

        internal static void HandOffForceExecuteCond(string logicId,
            GameLogicsNativeCallAdmission admission)
        {
            HandOffForceExecution(GameLogicsRequestKind.ForceExecuteCond,
                logicId, admission);
        }

        /// <summary>
        /// Production prefix entry for <see cref="GameLogics.ForceExecute"/>.
        /// Returns true only when the native call may run on this peer; a
        /// routed member and a refused online call both receive false.
        /// </summary>
        internal static bool RunForceExecutePrefix(GameLogics target,
            string logicId, ref bool result)
        {
            return RunForceExecutionPrefix(target, logicId, conditional: false,
                ref result);
        }

        /// <summary>Production prefix entry for the conditional native call.</summary>
        internal static bool RunForceExecuteCondPrefix(GameLogics target,
            string logicId, ref bool result)
        {
            return RunForceExecutionPrefix(target, logicId, conditional: true,
                ref result);
        }

        private static bool RunForceExecutionPrefix(GameLogics target,
            string logicId, bool conditional, ref bool result)
        {
            GameLogicsNativeCallAdmission admission =
                ClassifyForceExecution(target);
            if (admission?.Disposition ==
                GameLogicsNativeCallDisposition.RunNative)
                return true;

            if (admission?.Disposition ==
                GameLogicsNativeCallDisposition.RouteToHost)
            {
                if (conditional)
                    HandOffForceExecuteCond(logicId, admission);
                else
                    HandOffForceExecute(logicId, admission);
            }

            // A member route or a refused/stale connected call never runs
            // locally and keeps the native result false.
            result = false;
            return false;
        }

        /// <summary>
        /// Hands one routed call to the host. The native call's result on a
        /// member is always false, and the call never runs locally.
        /// </summary>
        private static void HandOff(GameLogicsRequestKind kind, string logicId)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                CoopMod.Logger.LogWarning("[GameLogics] Request not sent: the host command path is not open. Nothing ran.");
                GameLogicsRequestMemberPath.HandOff(kind, logicId, () => new byte[0], (p, i) => false, out bool _);
                return;
            }

            GameLogicsRequestMemberPath.HandOff(kind, logicId, () => Guid.NewGuid().ToByteArray(),
                (payload, intent) =>
                {
                    if (!GameLogicsRequestCodec.TryDeriveTrigger(payload, out ActorOperationTriggerIdentity trigger))
                        return false;

                    if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                            outcome => LogAnswer(kind, logicId, outcome),
                            out byte[] message, out HostCommandClientFailure failure))
                    {
                        CoopMod.Logger.LogWarning("[GameLogics] Request not sent: " + failure);
                        return false;
                    }

                    transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
                    return true;
                }, out bool _);
        }

        private static void HandOffForceExecution(GameLogicsRequestKind kind,
            string logicId, GameLogicsNativeCallAdmission admission)
        {
            ForceExecutionRouteContext context = admission?.RouteContext as
                ForceExecutionRouteContext;
            if (context == null || !context.RequiresSender ||
                !IsPassiveForceExecutionContextCurrent(context))
            {
                CoopMod.Logger.LogWarning(
                    "[GameLogics] Request not sent: the forced-execution admission changed. Nothing ran.");
                return;
            }

            HostCommandClientSender sender = context.Sender;
            SteamP2PManager transport = context.Transport;
            GameLogicsRequestMemberPath.HandOff(kind, logicId,
                () => Guid.NewGuid().ToByteArray(),
                (payload, intent) =>
                {
                    if (!IsPassiveForceExecutionContextCurrent(context) ||
                        !GameLogicsRequestCodec.TryDeriveTrigger(payload,
                            out ActorOperationTriggerIdentity trigger))
                        return false;

                    byte[] message = null;
                    HostCommandClientFailure failure =
                        HostCommandClientFailure.None;
                    bool dispatched = GameLogicsNativeCallPolicy.TryDispatch(
                        () => IsPassiveForceExecutionContextCurrent(context),
                        () =>
                        {
                            bool prepared = sender.TrySend(trigger, payload,
                                intent, SteamP2PManager.HostCommandNowTicks(),
                                outcome => LogAnswer(kind, logicId, outcome),
                                () => IsPassiveForceExecutionContextCurrent(context),
                                out byte[] preparedMessage,
                                out HostCommandClientFailure prepareFailure);
                            message = preparedMessage;
                            failure = prepareFailure;
                            return prepared;
                        },
                        () => transport.SendHostCommandRequestFromClient(
                            context.Session.HostSteamId, message,
                            sender.GetRequestAdmissionGuard(message)));
                    if (!dispatched)
                    {
                        CoopMod.Logger.LogWarning(
                            failure == HostCommandClientFailure.None
                                ? "[GameLogics] Request not sent: the forced-execution admission changed. Nothing ran."
                                : "[GameLogics] Request not sent: " + failure);
                    }
                    return dispatched;
                }, out bool _);
        }

        private static void LogAnswer(GameLogicsRequestKind kind, string logicId, HostCommandOutcome outcome)
        {
            bool applied = outcome != null &&
                outcome.Kind == HostCommandOutcomeKind.Completed &&
                outcome.Result != null &&
                outcome.Result.Disposition == HostCommandDisposition.Committed &&
                GameLogicsRequestCodec.TryReadAnswer(outcome.Result.GetCanonicalResult(), out byte code) &&
                code == GameLogicsRequestCodec.AppliedCode;
            if (!applied)
                CoopMod.Logger.LogInfo("[GameLogics] Host did not apply " + kind + " for " + logicId + ".");
        }

        /// <summary>The host's logic table, read from its save at the moment of the question.</summary>
        internal sealed class NativeGameLogicsRequestFacts : IGameLogicsRequestFacts
        {
            public bool HasLogic(string logicId)
            {
                if (!GameLogicsRequestCodec.IsBoundedLogicId(logicId))
                    return false;
                if (GameBalance.me?.GetDataOrNull<LogicDefinition>(logicId) == null)
                    return false;

                GameLogics logics = MainGame.me?.save?.game_logics;
                if (logics == null || LogicsField == null || LogicIdField == null)
                    return false;

                if (!(LogicsField.GetValue(logics) is List<LogicData> rows))
                    return false;
                foreach (LogicData row in rows)
                {
                    if (row != null && (string)LogicIdField.GetValue(row) == logicId)
                        return true;
                }
                return false;
            }
        }

        /// <summary>The native side of an applied request, on the host only.</summary>
        internal sealed class NativeGameLogicsRequestEffects : IGameLogicsRequestEffects
        {
            public void Apply(GameLogicsRequestKind kind, string logicId)
            {
                try
                {
                    HandleRequest(kind, logicId);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[GameLogics] Applied " + kind + " for " + logicId +
                        " failed natively: " + ex.GetType().Name);
                }
            }

            private void HandleRequest(GameLogicsRequestKind kind, string logicId)
            {
                GameLogics logics = MainGame.me?.save?.game_logics;
                if (logics == null)
                    return;

                switch (kind)
                {
                    case GameLogicsRequestKind.BlackList:
                        logics.AddToBlackList(logicId);
                        break;
                    case GameLogicsRequestKind.ForceExecute:
                        logics.ForceExecute(logicId);
                        break;
                    case GameLogicsRequestKind.ForceExecuteCond:
                        logics.ForceExecuteCond(logicId);
                        break;
                }
            }
        }

        internal static GameLogicsRequestRouteSources Live()
        {
            return new GameLogicsRequestRouteSources(new NativeGameLogicsRequestFacts(),
                new NativeGameLogicsRequestEffects(), message => CoopMod.Logger.LogInfo(message));
        }
    }
}
