using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using HarmonyLib;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    // Native glue for the platform achievement relay (decision 114, opcode 137). Portable policy and
    // ledger rules live in AchievementRelayPolicy. This file binds them to exact native event/save roots.
    internal static class AchievementRelayPatches
    {
        private static readonly AchievementRelayLedger relayed = new AchievementRelayLedger();
        private static readonly AchievementNativeCallbackScopeAuthority<HostAwardReceipt> hostAwardReceipts =
            new AchievementNativeCallbackScopeAuthority<HostAwardReceipt>();
        private static readonly AchievementNativeCallbackScopeAuthority<HistoricalSaveRepairScope> historicalRepairs =
            new AchievementNativeCallbackScopeAuthority<HistoricalSaveRepairScope>();

        [ThreadStatic]
        private static CampaignCompletionScope currentCampaignCompletion;


        internal sealed class CampaignCompletionScope
        {
            internal readonly CampaignCompletionScope Parent;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly AchievementsSystem Achievements;
            internal readonly SteamP2PManager Transport;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly ulong Epoch;

            internal CampaignCompletionScope(CampaignCompletionScope parent, MainGame game, GameSave save,
                AchievementsSystem achievements, SteamP2PManager transport,
                ActorOperationSessionBinding session, ulong epoch)
            {
                Parent = parent;
                Game = game;
                Save = save;
                Achievements = achievements;
                Transport = transport;
                Session = session;
                Epoch = epoch;
            }

            internal bool IsCurrent(AchievementsSystem source)
            {
                return ReferenceEquals(currentCampaignCompletion, this) &&
                    ReferenceEquals(source, Achievements) && Game != null && Save != null &&
                    Achievements != null && Transport != null && Session != null && Epoch != 0UL &&
                    Session.Role == ActorOperationSessionRole.Host && Session.Epoch == Epoch &&
                    Session.LocalActorSteamId == Session.HostSteamId && OnlineCoopManager.Instance?.IsHost == true &&
                    ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, Save) &&
                    ReferenceEquals(Save.achievements, Achievements) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                    Transport.TryGetSessionEpoch(out ulong liveEpoch) && liveEpoch == Epoch &&
                    SteamUser.GetSteamID().m_SteamID == Session.LocalActorSteamId;
            }
        }

        internal sealed class HistoricalSaveRepairScope
        {
            internal readonly HistoricalSaveRepairScope Parent;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal AchievementsSystem Achievements;
            internal readonly SteamP2PManager Transport;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly ulong Epoch;
            internal readonly JoinerProfileManager StartupOwner;
            internal readonly object StartupReceipt;
            internal readonly CampaignCharacterOwnerHistory ForeignOriginHistory;

            internal HistoricalSaveRepairScope(HistoricalSaveRepairScope parent, MainGame game,
                GameSave save, AchievementsSystem achievements, SteamP2PManager transport,
                ActorOperationSessionBinding session, JoinerProfileManager startupOwner = null,
                object startupReceipt = null,
                CampaignCharacterOwnerHistory foreignOriginHistory = null)
            {
                Parent = parent;
                Game = game;
                Save = save;
                Achievements = achievements;
                Transport = transport;
                Session = session;
                Epoch = session?.Epoch ?? 0UL;
                StartupOwner = startupOwner;
                StartupReceipt = startupReceipt;
                ForeignOriginHistory = foreignOriginHistory;
            }

            internal bool IsCurrentAtEntry()
            {
                bool clientAuthority = Session?.Role == ActorOperationSessionRole.Client &&
                    Session.LocalActorSteamId != 0UL &&
                    Session.LocalActorSteamId != Session.HostSteamId;
                bool foreignOriginHostAuthority = HasCurrentForeignOriginHostAuthority();
                return Game != null && Save != null && Transport != null && Session != null && Epoch != 0UL &&
                    (clientAuthority || foreignOriginHostAuthority) && Session.Epoch == Epoch &&
                    (Achievements == null || ReferenceEquals(Save.achievements, Achievements)) &&
                    ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, Save) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                    Transport.TryGetSessionEpoch(out ulong liveEpoch) && liveEpoch == Epoch &&
                    Session.LocalActorSteamId == SteamUser.GetSteamID().m_SteamID;
            }

            private bool HasCurrentForeignOriginHostAuthority() =>
                ForeignOriginHistory != null && StartupOwner != null && StartupReceipt != null &&
                Session?.Role == ActorOperationSessionRole.Host &&
                Session.LocalActorSteamId != 0UL &&
                Session.LocalActorSteamId == Session.HostSteamId &&
                StartupOwner.IsForeignLegacyOriginNativeStartupReceiptEvidenceCurrent(
                    StartupReceipt, Save, Session, ForeignOriginHistory);

            internal bool StillTargetsBoundSave
            {
                get
                {
                    bool clientAuthority = Session?.Role == ActorOperationSessionRole.Client &&
                        Session.LocalActorSteamId != 0UL &&
                        Session.LocalActorSteamId != Session.HostSteamId;
                    return Game != null && Save != null && Transport != null && Session != null && Epoch != 0UL &&
                        Session.Epoch == Epoch &&
                        (clientAuthority || HasCurrentForeignOriginHostAuthority()) &&
                        ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, Save) &&
                        (Achievements == null || ReferenceEquals(Save.achievements, Achievements)) &&
                        ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                        ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                        Transport.TryGetSessionEpoch(out ulong liveEpoch) && liveEpoch == Epoch &&
                        SteamUser.GetSteamID().m_SteamID == Session.LocalActorSteamId;
                }
            }

            internal bool BindCurrentAchievements()
            {
                if (!StillTargetsBoundSave || Save.achievements == null)
                    return false;
                if (Achievements == null)
                    Achievements = Save.achievements;
                return ReferenceEquals(Achievements, Save.achievements);
            }

            internal bool BindExactAchievements(AchievementsSystem candidate)
            {
                if (!StillTargetsBoundSave || candidate == null ||
                    !ReferenceEquals(Save.achievements, candidate))
                    return false;
                if (Achievements == null)
                    Achievements = candidate;
                return ReferenceEquals(Achievements, candidate);
            }
        }

        internal sealed class HostAwardReceiveContext
        {
            internal readonly CSteamID Sender;
            internal readonly ulong Epoch;
            internal readonly CSteamID Recipient;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly AchievementsSystem Achievements;
            internal readonly GameBalance Balance;
            internal readonly SteamP2PManager Transport;
            internal readonly ActorOperationSessionBinding Session;

            internal HostAwardReceiveContext(CSteamID sender, ulong epoch, CSteamID recipient,
                MainGame game, GameSave save, AchievementsSystem achievements, GameBalance balance,
                SteamP2PManager transport, ActorOperationSessionBinding session)
            {
                Sender = sender;
                Epoch = epoch;
                Recipient = recipient;
                Game = game;
                Save = save;
                Achievements = achievements;
                Balance = balance;
                Transport = transport;
                Session = session;
            }

            internal bool IsCurrent()
            {
                return Sender.m_SteamID != 0UL && Epoch != 0UL && Recipient.m_SteamID != 0UL &&
                    Game != null && Save != null && Achievements != null && Balance != null &&
                    Transport != null && Session != null &&
                    Session.Role == ActorOperationSessionRole.Client &&
                    Session.HostSteamId == Sender.m_SteamID &&
                    Session.LocalActorSteamId == Recipient.m_SteamID && Session.Epoch == Epoch &&
                    ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, Save) &&
                    ReferenceEquals(Save.achievements, Achievements) &&
                    ReferenceEquals(GameBalance.me, Balance) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                    Transport.TryGetSessionEpoch(out ulong liveEpoch) && liveEpoch == Epoch &&
                    SteamUser.GetSteamID().m_SteamID == Recipient.m_SteamID &&
                    SteamP2PManager.IsExactCurrentLobbyOwner(Sender);
            }
        }

        internal sealed class HostAwardReceipt
        {
            internal readonly HostAwardReceipt Parent;
            internal readonly AchievementDefinition Definition;
            private readonly HostAwardReceiveContext context;

            internal HostAwardReceipt(HostAwardReceipt parent,
                HostAwardReceiveContext context, AchievementDefinition definition)
            {
                Parent = parent;
                this.context = context;
                Definition = definition;
            }

            internal bool IsCurrent(AchievementDefinition definition)
            {
                return hostAwardReceipts.IsCurrent(this) &&
                    ReferenceEquals(Definition, definition) && context != null && context.IsCurrent();
            }
        }

        internal sealed class UnlockInvocation
        {
            internal readonly bool PlatformAvailable;
            internal readonly CampaignCompletionScope CampaignCompletion;
            internal readonly ulong[] EligiblePeers;
            internal readonly bool AllowNativeCall;
            internal readonly HostAwardReceipt HostAward;

            internal UnlockInvocation(bool platformAvailable, CampaignCompletionScope scope,
                ulong[] eligiblePeers, bool allowNativeCall, HostAwardReceipt hostAward)
            {
                PlatformAvailable = platformAvailable;
                CampaignCompletion = scope;
                EligiblePeers = eligiblePeers ?? Array.Empty<ulong>();
                AllowNativeCall = allowNativeCall;
                HostAward = hostAward;
            }
        }

        private static bool IsLocalHost => OnlineCoopManager.Instance?.IsHost == true;

        public static void Enable()
        {
            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (p2p != null)
            {
                p2p.OnAchievementRelayReceived -= ReceiveAchievementRelayFrame;
                p2p.OnAchievementRelayReceived += ReceiveAchievementRelayFrame;
            }
        }

        public static void Disable()
        {
            relayed.Reset();
            currentCampaignCompletion = null;
            historicalRepairs.ClearCurrent();
            hostAwardReceipts.ClearCurrent();
            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (p2p != null)
                p2p.OnAchievementRelayReceived -= ReceiveAchievementRelayFrame;
        }

        // This scope records only provenance. The party roster is deliberately snapshotted later,
        // immediately before the native platform callback for an achievement that actually completed.
        internal static CampaignCompletionScope BeginCampaignCompletion(AchievementsSystem source)
        {
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            ulong epoch = 0UL;
            if (transport == null || !transport.TryGetSessionEpoch(out epoch))
                epoch = 0UL;

            var scope = new CampaignCompletionScope(currentCampaignCompletion, game, save,
                source, transport, session, epoch);
            currentCampaignCompletion = scope;
            return scope;
        }

        internal static void EndCampaignCompletion(CampaignCompletionScope scope)
        {
            if (scope != null && ReferenceEquals(currentCampaignCompletion, scope))
                currentCampaignCompletion = scope.Parent;
        }

        internal static UnlockInvocation CaptureUnlockInvocation(AchievementDefinition definition)
        {
            HostAwardReceipt award = hostAwardReceipts.Current;
            bool verifiedHostAward = award != null && award.IsCurrent(definition);
            bool historicalRepair = HasHistoricalRepairForCurrentSave();
            bool allowNativeCall = AchievementRelayPolicy.ShouldRunPlatformAward(
                historicalRepair, verifiedHostAward);

            CampaignCompletionScope completion = currentCampaignCompletion;
            ulong[] eligiblePeers = Array.Empty<ulong>();
            if (allowNativeCall && !historicalRepair && !verifiedHostAward && completion != null &&
                completion.IsCurrent(completion.Achievements))
            {
                try
                {
                    CSteamID[] peers = completion.Transport.GetCurrentAdmittedRemotePeers();
                    eligiblePeers = new ulong[peers.Length];
                    for (int i = 0; i < peers.Length; i++)
                        eligiblePeers[i] = peers[i].m_SteamID;
                }
                catch
                {
                    // The native award may complete locally, but a failed roster snapshot grants no party entitlement.
                    completion = null;
                }
            }
            else
            {
                completion = null;
            }

            return new UnlockInvocation(SteamManager.Initialized, completion, eligiblePeers,
                allowNativeCall, verifiedHostAward ? award : null);
        }

        internal static IDisposable BeginHistoricalRemoteSaveRepair(GameSave save)
        {
            ActorOperationSessionBinding session = null;
            bool admitted = false;
            JoinerProfileManager startupOwner = null;
            object startupReceipt = null;
            CampaignCharacterOwnerHistory foreignOriginHistory = null;
            ReceivedSaveLoadCallbackBinding received = ReceivedSaveLoadCallbackBinding.CurrentCallback;
            if (received != null)
                admitted = received.IsCurrentRemoteCampaignLoad(save, out session);

            if (!admitted && NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt, out _))
            {
                startupOwner = owner;
                startupReceipt = receipt;
                admitted = owner.IsRemoteNativeStartupReceiptSave(receipt, save, out session);
                if (!admitted)
                    admitted = owner.IsForeignLegacyOriginNativeStartupReceiptSave(
                        receipt, save, out session, out foreignOriginHistory);
            }

            if (!admitted)
                return null;

            MainGame game = MainGame.me;
            SteamP2PManager transport = SteamP2PManager.Instance;
            AchievementsSystem achievements = save?.achievements;
            bool clientRepair = session?.Role == ActorOperationSessionRole.Client &&
                session.LocalActorSteamId != 0UL && session.LocalActorSteamId != session.HostSteamId;
            bool foreignOriginHostRepair = foreignOriginHistory != null &&
                session?.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId != 0UL && session.LocalActorSteamId == session.HostSteamId;
            if (game == null || !ReferenceEquals(game.save, save) ||
                transport == null || session == null ||
                (!clientRepair && !foreignOriginHostRepair) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !transport.TryGetSessionEpoch(out ulong epoch) || epoch != session.Epoch)
                return null;

            var scope = new HistoricalSaveRepairScope(historicalRepairs.Current, game, save,
                achievements, transport, session,
                foreignOriginHostRepair ? startupOwner : null,
                foreignOriginHostRepair ? startupReceipt : null,
                foreignOriginHostRepair ? foreignOriginHistory : null);
            return historicalRepairs.Enter(scope, candidate => candidate.IsCurrentAtEntry());
        }

        internal static bool ShouldSuppressHistoricalVerify(AchievementsSystem achievements)
        {
            for (HistoricalSaveRepairScope scope = historicalRepairs.Current; scope != null; scope = scope.Parent)
                if (scope.BindExactAchievements(achievements))
                    return true;
            return false;
        }

        private static bool HasHistoricalRepairForCurrentSave()
        {
            for (HistoricalSaveRepairScope scope = historicalRepairs.Current; scope != null; scope = scope.Parent)
                if (scope.StillTargetsBoundSave)
                {
                    scope.BindCurrentAchievements();
                    return true;
                }
            return false;
        }

        private static HostAwardReceiveContext CaptureHostAwardReceiveContext(CSteamID sender, ulong epoch)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            AchievementsSystem achievements = save?.achievements;
            GameBalance balance = GameBalance.me;
            CSteamID recipient = SteamUser.GetSteamID();
            if (sender.m_SteamID == 0UL || epoch == 0UL ||
                recipient.m_SteamID == 0UL ||
                transport == null || session == null || session.Role != ActorOperationSessionRole.Client ||
                session.HostSteamId != sender.m_SteamID || session.LocalActorSteamId != recipient.m_SteamID ||
                session.Epoch != epoch || !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !transport.TryGetSessionEpoch(out ulong liveEpoch) || liveEpoch != epoch ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(sender) || game == null || save == null ||
                achievements == null || balance == null || !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(save.achievements, achievements) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(GameBalance.me, balance))
                return null;

            var context = new HostAwardReceiveContext(sender, epoch, recipient, game, save,
                achievements, balance, transport, session);
            return context.IsCurrent() ? context : null;
        }

        private static IDisposable EnterHostAwardReceipt(HostAwardReceiveContext context,
            AchievementDefinition definition)
        {
            if (context == null || definition == null || !AchievementRelayFrame.IsValidId(definition.id) ||
                !context.IsCurrent())
                return null;
            var receipt = new HostAwardReceipt(hostAwardReceipts.Current, context, definition);
            return hostAwardReceipts.Enter(receipt, candidate =>
                ReferenceEquals(candidate, receipt) && candidate.IsCurrent(definition));
        }

        internal static void RelayHostUnlock(AchievementDefinition achievement, UnlockInvocation invocation)
        {
            try
            {
                CampaignCompletionScope completion = invocation?.CampaignCompletion;
                if (achievement == null || invocation == null || !invocation.AllowNativeCall ||
                    invocation.HostAward != null || completion == null ||
                    !completion.IsCurrent(completion.Achievements) ||
                    invocation.EligiblePeers.Length == 0 ||
                    !AchievementRelayFrame.IsValidId(achievement.id))
                    return;

                SteamP2PManager transport = completion.Transport;
                ulong epoch = completion.Epoch;
                if (!IsLocalHost || transport == null ||
                    !transport.TryGetSessionEpoch(out ulong liveEpoch) || liveEpoch != epoch)
                    return;

                bool achieved = false;
                bool verified = invocation.PlatformAvailable &&
                    SteamUserStats.GetAchievement(achievement.id, out achieved) && achieved;
                bool alreadyRelayed = relayed.IsClaimed(epoch, achievement.id);
                if (!AchievementRelayPolicy.ShouldRelayUnlock(true, true,
                    invocation.PlatformAvailable, verified, alreadyRelayed))
                    return;

                if (!relayed.TryQueue(epoch, achievement.id, invocation.EligiblePeers,
                    SteamP2PManager.HostCommandNowTicks() / 10000000f))
                    return;

                Tick();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[AchievementRelay] The unlock of '{achievement?.id}' was not relayed: {ex.Message}");
            }
        }

        internal static void Tick()
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!IsLocalHost || transport == null || !transport.TryGetSessionEpoch(out ulong epoch) || epoch == 0UL)
                return;

            float now = SteamP2PManager.HostCommandNowTicks() / 10000000f;
            foreach (AchievementRelayLedger.Delivery delivery in relayed.GetDue(epoch, now))
            {
                byte[] body = AchievementRelayFrame.Encode(delivery.Epoch, new[] { delivery.Id });
                bool accepted = body != null && transport.SendAchievementRelayToPeer(
                    new CSteamID(delivery.Recipient), body);
                relayed.RecordAttempt(delivery.Epoch, delivery.Id, delivery.Recipient, now, accepted);
            }
        }

        internal static void ReceiveAchievementRelayFrame(CSteamID sender, byte[] body)
        {
            try
            {
                AchievementRelayFrame.Frame frame;
                AchievementRelayFrame.Fault fault;
                if (!AchievementRelayFrame.TryDecode(body, out frame, out fault))
                {
                    CoopMod.Logger.LogInfo($"[AchievementRelay] Refused a frame from {sender.m_SteamID}: {fault}");
                    return;
                }

                HostAwardReceiveContext context = CaptureHostAwardReceiveContext(sender, frame.SessionEpoch);
                ulong localEpoch = context?.Epoch ?? 0UL;
                bool senderIsOwner = context != null;
                bool platform = SteamManager.Initialized;

                if (context == null)
                {
                    CoopMod.Logger.LogInfo($"[AchievementRelay] Did not apply a frame from {sender.m_SteamID}: the exact member receive context is stale.");
                    return;
                }

                foreach (string id in frame.Ids)
                {
                    AchievementDefinition definition = GameBalance.me?.GetDataOrNull<AchievementDefinition>(id);
                    bool achieved = false;
                    if (platform && definition != null)
                        SteamUserStats.GetAchievement(id, out achieved);

                    AchievementRelayVerdict verdict = AchievementRelayPolicy.JudgeMember(
                        IsLocalHost, senderIsOwner, frame.SessionEpoch, localEpoch,
                        platform, definition != null, achieved);
                    if (verdict != AchievementRelayVerdict.Apply)
                    {
                        CoopMod.Logger.LogInfo($"[AchievementRelay] Did not play '{id}' from {sender.m_SteamID}: {verdict}");
                        continue;
                    }

                    IDisposable receipt = EnterHostAwardReceipt(context, definition);
                    if (receipt == null)
                    {
                        CoopMod.Logger.LogInfo($"[AchievementRelay] Did not apply '{id}': the exact host award receipt is stale.");
                        continue;
                    }

                    using (receipt)
                        PlatformSpecific.OnAchievementComplete(definition);
                    CoopMod.Logger.LogInfo($"[AchievementRelay] Played '{id}' from the host on this player's account.");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[AchievementRelay] The frame was not applied: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Native historical repair and live achievement earning share OnAchievementComplete. The exact save scopes
    /// suppress only a received host campaign's historical platform repair; a host receipt can authorize a live award.
    /// </summary>
    [HarmonyPatch(typeof(PlatformSpecific), nameof(PlatformSpecific.OnAchievementComplete))]
    internal static class AchievementUnlockRelayPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(AchievementDefinition ach, out AchievementRelayPatches.UnlockInvocation __state)
        {
            __state = AchievementRelayPatches.CaptureUnlockInvocation(ach);
            return __state.AllowNativeCall;
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(AchievementDefinition ach,
            AchievementRelayPatches.UnlockInvocation __state, Exception __exception)
        {
            if (__exception == null)
                AchievementRelayPatches.RelayHostUnlock(ach, __state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameSave), nameof(GameSave.PrepareAfterLoad))]
    internal static class AchievementPrepareAfterLoadRepairScopePatch
    {
        [HarmonyPrefix]
        private static void Prefix(GameSave __instance, out IDisposable __state)
        {
            __state = AchievementRelayPatches.BeginHistoricalRemoteSaveRepair(__instance);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception, IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameSave), nameof(GameSave.LateSaveFixer))]
    internal static class AchievementLateSaveFixerRepairScopePatch
    {
        [HarmonyPrefix]
        private static void Prefix(GameSave __instance, out IDisposable __state)
        {
            __state = AchievementRelayPatches.BeginHistoricalRemoteSaveRepair(__instance);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception, IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }

    /// <summary>Skip VerifyAndSetMissedAchievements only for the exact received host save.</summary>
    [HarmonyPatch(typeof(AchievementsSystem), nameof(AchievementsSystem.VerifyAndSetMissedAchievements))]
    internal static class AchievementHistoricalVerifyPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(AchievementsSystem __instance)
        {
            return !AchievementRelayPatches.ShouldSuppressHistoricalVerify(__instance);
        }
    }

    /// <summary>Scopes provenance to the exact native transition that completed an achievement threshold.</summary>
    [HarmonyPatch(typeof(AchievementsSystem), nameof(AchievementsSystem.CheckKeyQuests))]
    internal static class CampaignAchievementCompletionPatch
    {
        [HarmonyPrefix]
        private static void CampaignAchievementCompletionPrefix(AchievementsSystem __instance,
            out AchievementRelayPatches.CampaignCompletionScope __state)
        {
            __state = AchievementRelayPatches.BeginCampaignCompletion(__instance);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(AchievementRelayPatches.CampaignCompletionScope __state,
            Exception __exception)
        {
            AchievementRelayPatches.EndCampaignCompletion(__state);
            return __exception;
        }
    }

    /// <summary>Retries only the event-time recipients whose reliable send was not accepted.</summary>
    [HarmonyPatch(typeof(SteamP2PManager), nameof(SteamP2PManager.Update))]
    internal static class AchievementRelayRetryPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            AchievementRelayPatches.Tick();
        }
    }

}
