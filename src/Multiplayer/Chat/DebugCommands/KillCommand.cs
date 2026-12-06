using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using GraveyardKeeperCoopMod.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        /// <summary>
        /// Session memory of the kill intents this peer decided as the host, issued
        /// as a member, or received as the target. Each table is bounded and keyed
        /// by session epoch, issuer and intent ID. Cleared with the session. A member
        /// that is the target of a grant also keeps the first outcome of each grant in
        /// its kill store, a file of its own next to the member store (P2D-S6), so a repeat after its own restart or a
        /// rejoin in the same epoch is answered the same and never applied again.
        /// </summary>
        private static readonly KillIntentLedger hostKillIntents = new KillIntentLedger();
        private static readonly KillIntentLedger issuedKillIntents = new KillIntentLedger();
        private static readonly KillIntentLedger grantedKillIntents = new KillIntentLedger();

        /// <summary>Longest target detail carried in an outcome, so the host's notice stays within its bound.</summary>
        private const int MaxKillDetailCharacters = 200;

        /// <summary>Forget every kill intent. Called when the lobby session ends.</summary>
        internal static void ResetKillIntentSession()
        {
            hostKillIntents.Clear();
            issuedKillIntents.Clear();
            grantedKillIntents.Clear();
        }

        private static void ExecuteKillCommand(
            List<string> args,
            Action<string> respond)
        {
            // /kill            -> whoever typed it
            // /kill <player>   -> that player
            if (args.Count > 2)
            {
                respond("Usage: /kill [player]");
                return;
            }

            if (!DebugCommandTargeting.TryCaptureLocal(
                    out DebugCommandTargetReceipt issuer,
                    out string captureFailure))
            {
                respond(captureFailure);
                return;
            }

            if (args.Count == 1)
            {
                respond(LocalPlayerKill.TryApply(
                    issuer,
                    out KillRefusal selfRefusal,
                    out string selfDetail)
                    ? "Killed yourself."
                    : KillCommandPolicy.Describe(selfRefusal) +
                      (string.IsNullOrWhiteSpace(selfDetail) ? string.Empty : " (" + selfDetail + ")"));
                return;
            }

            string requestedName = args[1];
            if (!KillCommandPolicy.TryValidateTargetName(requestedName, out string nameReason))
            {
                respond("Kill refused: " + nameReason + ".");
                return;
            }

            if (!DebugCommandTargeting.TryResolvePlayer(
                    issuer,
                    requestedName,
                    out DebugCommandTargetReceipt target,
                    out DebugCommandTargetResolution _,
                    out string resolutionFailure))
            {
                respond(resolutionFailure);
                return;
            }

            if (target.IsLocalTarget)
            {
                respond(LocalPlayerKill.TryApply(
                    target,
                    out KillRefusal namedRefusal,
                    out string namedDetail)
                    ? $"Killed {requestedName}."
                    : KillCommandPolicy.Describe(namedRefusal) +
                      (string.IsNullOrWhiteSpace(namedDetail) ? string.Empty : " (" + namedDetail + ")"));
                return;
            }

            if (!TrySendRemoteKill(target, requestedName, out string queuedReply))
            {
                respond("Failed to send the kill. Check that the player is still " +
                        "connected and try again.");
                return;
            }

            respond(queuedReply);
        }

        private static string[] CompleteKillCommand(CompletionContext context)
        {
            return context.ArgumentIndex == 1
                ? MatchPrefix(context.Partial, GetOnlinePlayerNames())
                : null;
        }

        /// <summary>
        /// Reach a remote target. The host owns the kill authority, so a member asks
        /// the host, and the host sends the kill to the peer that owns the
        /// character. Each route first records a fresh intent ID bound to the
        /// session epoch, so the issuer can tell its queued request apart from the
        /// host's approval and the target's outcome.
        /// </summary>
        private static bool TrySendRemoteKill(
            DebugCommandTargetReceipt target,
            string requestedName,
            out string reply)
        {
            reply = string.Empty;
            if (target == null || target.IsLocalTarget || !target.IsCurrent())
                return false;

            CSteamID targetId = new CSteamID(target.TargetSteamId);
            CSteamID issuerId = new CSteamID(target.IssuerSteamId);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (lobby == null || !lobby.IsInLobby ||
                online == null || !online.IsOnlineCoopEnabled ||
                p2p == null ||
                targetId == CSteamID.Nil || targetId == issuerId)
            {
                return false;
            }

            bool targetIsCurrentMember =
                online.GetRemotePlayerComponent(targetId) == target.TargetComponent &&
                target.TargetComponent?.wgo == target.TargetPlayer &&
                p2p.IsCurrentLobbyMember(targetId) &&
                lobby.IsPeerCompatibilityValidated(targetId);
            if (!KillCommandPolicy.TryValidateKillTarget(
                    targetId.m_SteamID,
                    target.IssuerSteamId,
                    targetIsCurrentMember,
                    out string targetReason))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Refused /kill target {targetId}: {targetReason}");
                return false;
            }

            if (!p2p.TryGetKillSessionEpoch(out ulong epoch))
                return false;

            if (lobby.IsHost)
            {
                if (!online.IsHost || !target.IsCurrent())
                    return false;

                ulong hostIntent = NewKillIntentId();
                var hostKey = new KillIntentKey(epoch, issuerId.m_SteamID, hostIntent);
                if (!hostKillIntents.HasRoomFor(hostKey) ||
                    !p2p.SendDebugKillGrant(targetId, issuerId, epoch, hostIntent))
                {
                    return false;
                }

                hostKillIntents.Record(
                    hostKey,
                    targetId.m_SteamID,
                    KillIntentStage.HostApproved,
                    $"Host approved the kill of {requestedName}.",
                    mayStart: true,
                    out _);
                reply = $"Kill sent to {requestedName}; the result follows.";
                return true;
            }

            if (online.IsHost)
                return false;

            CSteamID hostId = lobby.GetLobbyOwner();
            if (hostId == CSteamID.Nil || hostId == issuerId ||
                hostId != target.LobbyOwner || !p2p.IsCurrentLobbyMember(hostId) ||
                !target.IsCurrent())
            {
                return false;
            }

            ulong memberIntent = NewKillIntentId();
            var memberKey = new KillIntentKey(epoch, issuerId.m_SteamID, memberIntent);
            if (!issuedKillIntents.HasRoomFor(memberKey) ||
                !p2p.SendDebugKillRequest(targetId, epoch, memberIntent))
            {
                return false;
            }

            issuedKillIntents.Record(
                memberKey,
                targetId.m_SteamID,
                KillIntentStage.Queued,
                "Kill request queued with the host for " + requestedName + ".",
                mayStart: true,
                out _);
            reply = "Kill request queued with the host for " + requestedName + ".";
            return true;
        }

        /// <summary>
        /// Host: a member asked for a kill. The host checks the frame, the epoch and
        /// the intent, then answers an intent it already decided with that decision.
        /// A new intent is validated, recorded, and either applied to the host or
        /// forwarded to the target as a grant.
        /// </summary>
        internal static void HandleKillRequestMessage(
            CSteamID senderId,
            ref MsgReader reader)
        {
            if (!TryReadKillRequest(senderId, ref reader, out ulong epoch, out ulong intentId, out CSteamID targetId))
                return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            CSteamID localId = SteamUser.GetSteamID();
            bool senderIsAdmittedMember =
                online != null && online.GetRemotePlayer(senderId) != null;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                online == null || !online.IsOnlineCoopEnabled || !online.IsHost ||
                !CanUseGameState() || senderId == localId || p2p == null ||
                !senderIsAdmittedMember ||
                !p2p.IsCurrentLobbyMember(senderId) ||
                !lobby.IsPeerCompatibilityValidated(senderId))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill request outside an active " +
                    $"authenticated host session: sender={senderId}");
                return;
            }

            if (!p2p.TryGetKillSessionEpoch(out ulong hostEpoch) || hostEpoch != epoch)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill request from {senderId}: " +
                    "the request names another session epoch");
                return;
            }

            var key = new KillIntentKey(epoch, senderId.m_SteamID, intentId);
            if (hostKillIntents.TryGet(key, out KillIntentEntry earlier))
            {
                // Already decided in this session: the earlier decision is the answer.
                SendKillRequestResult(senderId, epoch, intentId, earlier.Stage, earlier.Message);
                CoopMod.Logger.LogInfo(
                    $"[DebugCommands] Answered a repeated /kill request from {senderId} " +
                    $"with its earlier stage {earlier.Stage}");
                return;
            }

            if (!hostKillIntents.HasRoomFor(key))
            {
                SendKillRequestResult(
                    senderId,
                    epoch,
                    intentId,
                    KillIntentStage.HostRefused,
                    "Kill request rejected: the host remembers too many kill requests this session.");
                return;
            }

            bool targetIsCurrentMember = targetId == localId ||
                (online.GetRemotePlayer(targetId) != null &&
                 p2p.IsCurrentLobbyMember(targetId) &&
                 lobby.IsPeerCompatibilityValidated(targetId));
            if (!KillCommandPolicy.TryValidateKillRequest(
                    senderId.m_SteamID,
                    localId.m_SteamID,
                    targetId.m_SteamID,
                    senderIsAdmittedMember,
                    targetIsCurrentMember,
                    out string requestReason))
            {
                RefuseKillRequest(
                    senderId,
                    key,
                    targetId,
                    "Kill request rejected: " + requestReason + ".");
                return;
            }

            if (!SessionAuthorityConfig.EnableCheats)
            {
                RefuseKillRequest(
                    senderId,
                    key,
                    targetId,
                    "Kill request rejected: cheats are disabled by the host.");
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill request from {senderId}: " +
                    "host cheats are disabled");
                return;
            }

            if (targetId == localId)
            {
                string requesterName = GetCommandPlayerName(senderId);
                hostKillIntents.Record(
                    key,
                    localId.m_SteamID,
                    KillIntentStage.HostApproved,
                    $"Host approved the kill of itself at {requesterName}'s request.",
                    mayStart: true,
                    out _);
                SendKillRequestResult(
                    senderId,
                    epoch,
                    intentId,
                    KillIntentStage.HostApproved,
                    $"Host approved the kill of itself at {requesterName}'s request.");

                bool applied = LocalPlayerKill.TryApply(out KillRefusal refusal, out string detail, out bool started);
                KillIntentStage stage = KillCommandPolicy.OutcomeStage(applied, started);
                string notice = applied
                    ? $"Host killed itself at {requesterName}'s request."
                    : started
                        ? "Host's death started, then a native error interrupted it."
                        : "Kill request failed: " + KillCommandPolicy.Describe(refusal);
                RecordAndAnswerIssuer(senderId, key, localId, stage, notice);
                ChatManager.AddMessage("[System] " + (applied
                    ? $"Killed at {requesterName}'s /kill request."
                    : notice));
                if (applied)
                {
                    CoopMod.Logger.LogInfo(
                        $"[DebugCommands] Applied host /kill for sender={senderId}");
                }
                else
                {
                    CoopMod.Logger.LogWarning(
                        $"[DebugCommands] Host /kill {(started ? "interrupted after its death started" : "refused")} " +
                        $"for {senderId}: {refusal} ({Truncate(detail)})");
                }

                return;
            }

            string targetName = GetCommandPlayerName(targetId);
            if (!p2p.SendDebugKillGrant(targetId, senderId, epoch, intentId))
            {
                RefuseKillRequest(
                    senderId,
                    key,
                    targetId,
                    $"Kill request failed: could not reach {targetName}.");
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Host failed to forward /kill request: " +
                    $"sender={senderId}, target={targetId}");
                return;
            }

            string approved = $"Host approved the kill of {targetName}.";
            hostKillIntents.Record(key, targetId.m_SteamID, KillIntentStage.HostApproved, approved, mayStart: true, out _);
            SendKillRequestResult(senderId, epoch, intentId, KillIntentStage.HostApproved, approved);
            CoopMod.Logger.LogInfo(
                $"[DebugCommands] Host forwarded /kill request: sender={senderId}, target={targetId}");
        }

        /// <summary>
        /// Target: the host granted a kill of this peer's character. The grant must
        /// name the current host and this peer's current epoch. An intent this peer
        /// already decided, in this session or in the kill store of an earlier run
        /// in the same epoch, is answered with that decision and never applied again.
        /// Otherwise the death is applied locally and its stage is reported to the host.
        /// With a kill store bound, the start is written before the death runs and
        /// the terminal stage after it; a store that cannot take the start refuses the
        /// kill, and a start with no terminal stage is answered as refused on a repeat.
        /// </summary>
        internal static void HandleKillGrantMessage(
            CSteamID senderId,
            ref MsgReader reader)
        {
            if (!TryReadKillGrant(senderId, ref reader, out ulong epoch, out CSteamID requesterId, out ulong intentId))
                return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            CSteamID hostId = lobby?.GetLobbyOwner() ?? CSteamID.Nil;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                online == null || !online.IsOnlineCoopEnabled || online.IsHost ||
                hostId == CSteamID.Nil || senderId != hostId ||
                p2p == null || !p2p.IsCurrentLobbyMember(senderId) ||
                !lobby.IsPeerCompatibilityValidated(senderId) ||
                online.GetRemotePlayer(senderId) == null)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected unauthorized DebugKillGrant from " +
                    $"{senderId}; expected current host {hostId}");
                return;
            }

            if (!p2p.TryGetKillSessionEpoch(out ulong localEpoch) || localEpoch != epoch)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill grant from {senderId}: " +
                    "the grant names another session epoch");
                return;
            }

            CSteamID localId = SteamUser.GetSteamID();
            var key = new KillIntentKey(epoch, requesterId.m_SteamID, intentId);
            if (grantedKillIntents.TryGet(key, out KillIntentEntry earlier))
            {
                // A duplicate grant never applies twice; the earlier stage is the answer.
                SendKillOutcome(epoch, requesterId, intentId, earlier.Stage, earlier.Message);
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Answered a duplicate /kill grant from {senderId} " +
                    $"with its earlier stage {earlier.Stage}");
                return;
            }

            // P2D-S6: the kill store (a file of its own next to the member store) holds the first outcome of every grant this
            // character decided in this epoch. Only a session with no typed campaign keeps the session memory above alone;
            // a typed campaign whose store cannot be opened refuses the kill instead of applying it with no stored row.
            MemberKillStoreBinding killBinding = MemberLocalStateGlue.TryBindKillOutcomeStore(out MemberKillOutcomeStore boundStore);
            MemberKillOutcomeStore killStore = null;
            bool killStoreMismatch = false;
            if (killBinding == MemberKillStoreBinding.Bound)
            {
                if (boundStore.LocalSteamId == localId.m_SteamID)
                    killStore = boundStore;
                else
                    killStoreMismatch = true;
            }

            if (killStore != null &&
                killStore.TryGet(epoch, requesterId.m_SteamID, intentId, out MemberKillStage remembered))
            {
                AnswerRememberedKillGrant(key, localId.m_SteamID, requesterId, remembered, senderId);
                return;
            }

            if (!grantedKillIntents.HasRoomFor(key))
            {
                SendKillOutcome(
                    epoch,
                    requesterId,
                    intentId,
                    KillIntentStage.TargetRefused,
                    "Kill refused: this player remembers too many kill grants this session.");
                return;
            }

            if (!SessionAuthorityConfig.EnableCheats)
            {
                const string cheatsOff = "Kill refused: cheats are disabled on this player's game.";
                grantedKillIntents.Record(key, localId.m_SteamID, KillIntentStage.TargetRefused, cheatsOff, mayStart: true, out _);
                if (killStore != null)
                    RecordKillOutcomeStage(key, killStore.CampaignId, killStore.LocalSteamId, MemberKillStage.TargetRefused);
                SendKillOutcome(epoch, requesterId, intentId, KillIntentStage.TargetRefused, cheatsOff);
                CoopMod.Logger.LogWarning("[DebugCommands] Rejected /kill grant: cheats are disabled.");
                return;
            }

            // The start is on disk before the native death runs. A store that cannot take it refuses the kill, because a
            // restart after an unrecorded death could not tell the repeat from a new grant. The campaign and the local
            // player of the store are captured here, so the terminal stage can be checked against them after the death.
            Guid killCampaign = killStore != null ? killStore.CampaignId : Guid.Empty;
            ulong killLocalSteamId = killStore != null ? killStore.LocalSteamId : 0UL;
            MemberLocalStateFailure startFailure = MemberLocalStateFailure.None;
            if (killBinding == MemberKillStoreBinding.Refused ||
                killStoreMismatch ||
                (killStore != null &&
                 !killStore.TryRecord(
                     epoch,
                     requesterId.m_SteamID,
                     intentId,
                     MemberKillStage.Started,
                     out startFailure)))
            {
                string notRecorded = DescribeUnrecordedKill(killBinding == MemberKillStoreBinding.Refused, killStoreMismatch, startFailure);
                grantedKillIntents.Record(key, localId.m_SteamID, KillIntentStage.TargetRefused, notRecorded, mayStart: true, out _);
                SendKillOutcome(epoch, requesterId, intentId, KillIntentStage.TargetRefused, notRecorded);
                CoopMod.Logger.LogWarning(
                    "[DebugCommands] Refused a /kill grant: the kill store could not record its start " +
                    $"({(killBinding == MemberKillStoreBinding.Refused ? "typed campaign unavailable" : killStoreMismatch ? "another local player" : startFailure.ToString())}).");
                return;
            }

            bool applied = LocalPlayerKill.TryApply(out KillRefusal refusal, out string detail, out bool started);
            KillIntentStage stage = KillCommandPolicy.OutcomeStage(applied, started);
            string outcome;
            if (applied)
            {
                outcome = "Killed on this player's game.";
                ChatManager.AddMessage(
                    $"[System] You were killed by {GetCommandPlayerName(requesterId)}'s /kill command.");
                CoopMod.Logger.LogInfo(
                    $"[DebugCommands] Applied host-authorized /kill: host={senderId}, " +
                    $"requester={requesterId}");
            }
            else if (started)
            {
                outcome = "The death started, then a native error interrupted it.";
                ChatManager.AddMessage(
                    "[System] Your death from a /kill started, then a native error interrupted it.");
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Host-authorized /kill interrupted after the death started: " +
                    $"{refusal} ({Truncate(detail)})");
            }
            else
            {
                outcome = KillCommandPolicy.Describe(refusal);
                ChatManager.AddMessage(
                    "[System] The host's /kill could not be applied: " +
                    KillCommandPolicy.Describe(refusal));
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Host-authorized /kill refused locally: " +
                    $"{refusal} ({detail})");
            }

            if (killStore != null)
            {
                RecordKillOutcomeStage(
                    key,
                    killCampaign,
                    killLocalSteamId,
                    stage == KillIntentStage.Executed ? MemberKillStage.Executed : MemberKillStage.TargetRefused);
            }

            grantedKillIntents.Record(key, localId.m_SteamID, stage, outcome, mayStart: true, out _);
            SendKillOutcome(epoch, requesterId, intentId, stage, outcome);
        }

        /// <summary>
        /// A grant this character already decided, found in its kill store: answer with the first outcome and apply
        /// nothing. A start with no terminal stage means the game ended between the death's start and its report, so it
        /// is answered as refused: the repeat must never kill the respawned character.
        /// </summary>
        private static void AnswerRememberedKillGrant(
            KillIntentKey key,
            ulong localSteamId,
            CSteamID requesterId,
            MemberKillStage remembered,
            CSteamID hostId)
        {
            KillIntentStage stage;
            string message;
            switch (remembered)
            {
                case MemberKillStage.Executed:
                    stage = KillIntentStage.Executed;
                    message = "Killed on this player's game.";
                    break;
                case MemberKillStage.TargetRefused:
                    stage = KillIntentStage.TargetRefused;
                    message = "Kill refused: this player's game already refused this kill.";
                    break;
                default:
                    stage = KillIntentStage.TargetRefused;
                    message = "Kill refused: this player's game ended before it reported the first attempt.";
                    break;
            }

            grantedKillIntents.Record(key, localSteamId, stage, message, mayStart: true, out _);
            SendKillOutcome(key.Epoch, requesterId, key.Intent, stage, message);
            CoopMod.Logger.LogWarning(
                $"[DebugCommands] Answered a repeated /kill grant from {hostId} " +
                $"with the stage {remembered} kept in the kill store");
        }

        /// <summary>
        /// Write a stage of one granted kill to the kill store, after the step that may have run game callbacks. A
        /// callback may have ended the session or rebound the store to another campaign or player, so the session epoch,
        /// the local Steam ID and the store's campaign and local player are compared with the ones captured when the
        /// start was written. A skipped or failed write leaves the earlier stage, so a repeat is refused, not applied.
        /// </summary>
        private static void RecordKillOutcomeStage(
            KillIntentKey key,
            Guid capturedCampaign,
            ulong capturedLocalSteamId,
            MemberKillStage stage)
        {
            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (p2p == null ||
                !p2p.TryGetKillSessionEpoch(out ulong currentEpoch) ||
                currentEpoch != key.Epoch ||
                SteamUser.GetSteamID().m_SteamID != capturedLocalSteamId ||
                MemberLocalStateGlue.TryBindKillOutcomeStore(out MemberKillOutcomeStore current) != MemberKillStoreBinding.Bound ||
                current.CampaignId != capturedCampaign ||
                current.LocalSteamId != capturedLocalSteamId)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Did not store the /kill stage {stage}: the session changed meanwhile");
                return;
            }

            if (!current.TryRecord(key.Epoch, key.Issuer, key.Intent, stage, out MemberLocalStateFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Could not store the /kill stage {stage}: {failure}");
            }
        }

        /// <summary>What the target tells the host when the kill store could not take the start of a granted kill.</summary>
        private static string DescribeUnrecordedKill(bool campaignUnavailable, bool otherLocalPlayer, MemberLocalStateFailure failure)
        {
            if (campaignUnavailable)
                return "Kill refused: this player's campaign could not be checked just now, so the kill could not be recorded first.";
            if (!otherLocalPlayer && failure == MemberLocalStateFailure.KillOutcomesFull)
                return "Kill refused: this player's game already remembers " + MemberKillCodec.MaximumOutcomes +
                    " kill grants of this host session.";
            if (!otherLocalPlayer && failure == MemberLocalStateFailure.NewerFormat)
                return "Kill refused: this player's kill record belongs to another version of the mod and is left untouched.";
            return "Kill refused: this player's game could not record the kill first.";
        }

        /// <summary>
        /// Issuer: the host's stage for one of this peer's intents. Only a legal
        /// next stage for a known intent changes state. A delayed, repeated or
        /// unknown notice is dropped, so it can never move an intent backward.
        /// </summary>
        internal static void HandleKillResultMessage(
            CSteamID senderId,
            ref MsgReader reader)
        {
            if (!TryReadKillResult(senderId, ref reader, out ulong epoch, out ulong intentId, out KillIntentStage stage, out string message))
                return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            CSteamID hostId = lobby?.GetLobbyOwner() ?? CSteamID.Nil;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                online == null || !online.IsOnlineCoopEnabled || online.IsHost ||
                hostId == CSteamID.Nil || senderId != hostId ||
                !lobby.IsPeerCompatibilityValidated(senderId) ||
                !SteamP2PManager.Instance.IsCurrentLobbyMember(senderId))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected unauthorized DebugKillResult from " +
                    $"{senderId}; expected current host {hostId}");
                return;
            }

            if (!SteamP2PManager.Instance.TryGetKillSessionEpoch(out ulong localEpoch) || localEpoch != epoch)
            {
                CoopMod.Logger.LogWarning("[DebugCommands] Dropped a /kill result from another session epoch.");
                return;
            }

            var key = new KillIntentKey(epoch, SteamUser.GetSteamID().m_SteamID, intentId);
            if (!issuedKillIntents.TryGet(key, out KillIntentEntry known))
            {
                CoopMod.Logger.LogWarning("[DebugCommands] Dropped a /kill result for an unknown intent.");
                return;
            }

            KillIntentVerdict verdict = issuedKillIntents.Record(key, known.Target, stage, message, mayStart: false, out _);
            if (verdict != KillIntentVerdict.Recorded)
            {
                CoopMod.Logger.LogInfo(
                    $"[DebugCommands] Ignored a /kill result for a decided intent: {verdict}");
                return;
            }

            ChatManager.AddMessage("[System] " + message);
            CoopMod.Logger.LogInfo(
                $"[DebugCommands] Host /kill result: stage={stage}, message='{message}'");
        }

        /// <summary>
        /// Host: the target's stage for a grant the host approved. The sender must be
        /// that intent's target, the intent must be known, and the stage must follow
        /// HostApproved. The issuer is then told; a repeated outcome changes nothing.
        /// </summary>
        internal static void HandleKillOutcomeMessage(
            CSteamID senderId,
            ref MsgReader reader)
        {
            if (!TryReadKillOutcome(senderId, ref reader, out ulong epoch, out CSteamID requesterId, out ulong intentId, out KillIntentStage stage, out string detail))
                return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            CSteamID localId = SteamUser.GetSteamID();
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                online == null || !online.IsOnlineCoopEnabled || !online.IsHost ||
                !CanUseGameState() || senderId == localId || p2p == null ||
                online.GetRemotePlayer(senderId) == null ||
                !p2p.IsCurrentLobbyMember(senderId) ||
                !lobby.IsPeerCompatibilityValidated(senderId))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill outcome outside an active " +
                    $"authenticated host session: sender={senderId}");
                return;
            }

            if (!p2p.TryGetKillSessionEpoch(out ulong hostEpoch) || hostEpoch != epoch)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Rejected /kill outcome from {senderId}: another session epoch");
                return;
            }

            var key = new KillIntentKey(epoch, requesterId.m_SteamID, intentId);
            if (!hostKillIntents.TryGet(key, out KillIntentEntry approved) ||
                approved.Target != senderId.m_SteamID)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Dropped /kill outcome from {senderId}: unknown intent or not its target");
                return;
            }

            string targetName = GetCommandPlayerName(senderId);
            string notice = stage == KillIntentStage.Executed
                ? $"{targetName} was killed."
                : $"{targetName} refused the kill: {detail}";
            KillIntentVerdict verdict = hostKillIntents.Record(
                key,
                senderId.m_SteamID,
                stage,
                notice,
                mayStart: false,
                out _);
            if (verdict != KillIntentVerdict.Recorded)
            {
                CoopMod.Logger.LogInfo($"[DebugCommands] Ignored a repeated /kill outcome: {verdict}");
                return;
            }

            if (requesterId == localId)
                ChatManager.AddMessage("[System] " + notice);
            else
                SendKillRequestResult(requesterId, epoch, intentId, stage, notice);
            CoopMod.Logger.LogInfo(
                $"[DebugCommands] Host recorded /kill outcome: stage={stage}, target={senderId}");
        }

        /// <summary>Record a host refusal for a request that may be remembered, and answer the member.</summary>
        private static void RefuseKillRequest(CSteamID requester, KillIntentKey key, CSteamID target, string message)
        {
            hostKillIntents.Record(key, target.m_SteamID, KillIntentStage.HostRefused, message, mayStart: true, out _);
            SendKillRequestResult(requester, key.Epoch, key.Intent, KillIntentStage.HostRefused, message);
            CoopMod.Logger.LogWarning($"[DebugCommands] Host refused /kill request from {requester}: {message}");
        }

        /// <summary>Record the host's own applied or refused outcome, and tell the issuer when it is another member.</summary>
        private static void RecordAndAnswerIssuer(
            CSteamID issuer,
            KillIntentKey key,
            CSteamID target,
            KillIntentStage stage,
            string notice)
        {
            hostKillIntents.Record(key, target.m_SteamID, stage, notice, mayStart: false, out _);
            SendKillRequestResult(issuer, key.Epoch, key.Intent, stage, notice);
        }

        private static void SendKillRequestResult(
            CSteamID requester,
            ulong epoch,
            ulong intentId,
            KillIntentStage stage,
            string message)
        {
            if (!SteamP2PManager.Instance.SendDebugKillResult(
                    requester,
                    epoch,
                    intentId,
                    stage,
                    message))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Failed to send /kill result to {requester}");
            }
        }

        private static void SendKillOutcome(
            ulong epoch,
            CSteamID requester,
            ulong intentId,
            KillIntentStage stage,
            string detail)
        {
            if (!SteamP2PManager.Instance.SendDebugKillOutcome(
                    epoch,
                    requester,
                    intentId,
                    stage,
                    Truncate(detail)))
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Failed to send /kill outcome for requester {requester}");
            }
        }

        private static ulong NewKillIntentId()
        {
            ulong id;
            do
            {
                id = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            }
            while (id == 0UL);
            return id;
        }

        private static string Truncate(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "no detail";
            return text.Length <= MaxKillDetailCharacters
                ? text
                : text.Substring(0, MaxKillDetailCharacters);
        }

        /// <summary>Shape of one request: version, session epoch, intent ID and one target Steam ID.</summary>
        private static bool TryReadKillRequest(
            CSteamID senderId,
            ref MsgReader reader,
            out ulong epoch,
            out ulong intentId,
            out CSteamID targetId)
        {
            epoch = 0UL;
            intentId = 0UL;
            targetId = CSteamID.Nil;
            try
            {
                if (reader.Length > KillCommandPolicy.MaxKillRequestPacketBytes ||
                    reader.Remaining != KillCommandPolicy.KillRequestPayloadBytes)
                {
                    throw new InvalidOperationException("invalid request packet size");
                }

                if (reader.ReadByte() != KillCommandPolicy.IntentFrameVersion)
                    throw new InvalidOperationException("unknown request version");

                epoch = reader.ReadUInt64();
                intentId = reader.ReadUInt64();
                targetId = new CSteamID(reader.ReadUInt64());
                if (targetId == CSteamID.Nil)
                    throw new InvalidOperationException("nil target");
                if (!KillCommandPolicy.TryValidateIntent(epoch, senderId.m_SteamID, intentId, out string reason))
                    throw new InvalidOperationException(reason);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Dropped malformed DebugKillRequest from " +
                    $"{senderId}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Shape of one grant: version, session epoch, requester Steam ID and intent ID.</summary>
        private static bool TryReadKillGrant(
            CSteamID senderId,
            ref MsgReader reader,
            out ulong epoch,
            out CSteamID requesterId,
            out ulong intentId)
        {
            epoch = 0UL;
            requesterId = CSteamID.Nil;
            intentId = 0UL;
            try
            {
                if (reader.Length > KillCommandPolicy.MaxKillGrantPacketBytes ||
                    reader.Remaining != KillCommandPolicy.KillGrantPayloadBytes)
                {
                    throw new InvalidOperationException("invalid grant packet size");
                }

                if (reader.ReadByte() != KillCommandPolicy.IntentFrameVersion)
                    throw new InvalidOperationException("unknown grant version");

                epoch = reader.ReadUInt64();
                requesterId = new CSteamID(reader.ReadUInt64());
                intentId = reader.ReadUInt64();
                if (requesterId == CSteamID.Nil)
                    throw new InvalidOperationException("nil requester");
                if (!KillCommandPolicy.TryValidateIntent(epoch, requesterId.m_SteamID, intentId, out string reason))
                    throw new InvalidOperationException(reason);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Dropped malformed DebugKillGrant from " +
                    $"{senderId}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Shape of one result: version, epoch, intent ID, a host stage and a bounded notice.</summary>
        private static bool TryReadKillResult(
            CSteamID senderId,
            ref MsgReader reader,
            out ulong epoch,
            out ulong intentId,
            out KillIntentStage stage,
            out string message)
        {
            epoch = 0UL;
            intentId = 0UL;
            stage = KillIntentStage.None;
            message = string.Empty;
            try
            {
                if (reader.Length > KillCommandPolicy.MaxKillResultPacketBytes ||
                    reader.Remaining < KillCommandPolicy.KillResultFixedPayloadBytes + 2)
                {
                    throw new InvalidOperationException("invalid result packet size");
                }

                if (reader.ReadByte() != KillCommandPolicy.IntentFrameVersion)
                    throw new InvalidOperationException("unknown result version");

                epoch = reader.ReadUInt64();
                intentId = reader.ReadUInt64();
                stage = (KillIntentStage)reader.ReadByte();
                if (!KillCommandPolicy.IsHostResultStage(stage))
                    throw new InvalidOperationException("stage " + stage + " is not a host result");
                message = reader.ReadString();
                if (reader.Remaining != 0)
                    throw new InvalidOperationException("trailing bytes in result payload");

                if (!KillCommandPolicy.TryValidateIntent(epoch, SteamUser.GetSteamID().m_SteamID, intentId, out string reason))
                    throw new InvalidOperationException(reason);
                if (!KillCommandPolicy.TryValidateKillResultMessage(message, out reason))
                    throw new InvalidOperationException("invalid result payload: " + reason);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Dropped malformed DebugKillResult from " +
                    $"{senderId}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Shape of one outcome: version, epoch, requester, intent ID, a target stage and a notice.</summary>
        private static bool TryReadKillOutcome(
            CSteamID senderId,
            ref MsgReader reader,
            out ulong epoch,
            out CSteamID requesterId,
            out ulong intentId,
            out KillIntentStage stage,
            out string detail)
        {
            epoch = 0UL;
            requesterId = CSteamID.Nil;
            intentId = 0UL;
            stage = KillIntentStage.None;
            detail = string.Empty;
            try
            {
                if (reader.Length > KillCommandPolicy.MaxKillOutcomePacketBytes ||
                    reader.Remaining < KillCommandPolicy.KillOutcomeFixedPayloadBytes + 2)
                {
                    throw new InvalidOperationException("invalid outcome packet size");
                }

                if (reader.ReadByte() != KillCommandPolicy.IntentFrameVersion)
                    throw new InvalidOperationException("unknown outcome version");

                epoch = reader.ReadUInt64();
                requesterId = new CSteamID(reader.ReadUInt64());
                intentId = reader.ReadUInt64();
                stage = (KillIntentStage)reader.ReadByte();
                if (!KillCommandPolicy.IsTargetOutcomeStage(stage))
                    throw new InvalidOperationException("stage " + stage + " is not a target outcome");
                detail = reader.ReadString();
                if (reader.Remaining != 0)
                    throw new InvalidOperationException("trailing bytes in outcome payload");

                if (requesterId == CSteamID.Nil)
                    throw new InvalidOperationException("nil requester");
                if (!KillCommandPolicy.TryValidateIntent(epoch, requesterId.m_SteamID, intentId, out string reason))
                    throw new InvalidOperationException(reason);
                if (string.IsNullOrWhiteSpace(detail) || detail.Length > MaxKillDetailCharacters)
                    throw new InvalidOperationException("invalid outcome detail");
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[DebugCommands] Dropped malformed DebugKillOutcome from " +
                    $"{senderId}: {ex.Message}");
                return false;
            }
        }
    }
}
