using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamLobbyManager
    {
        private sealed class DeferredRunningLobbyMember
        {
            internal string Name;
            internal float ExpiresAt;
        }

        private const float DeferredRunningLobbyMemberTimeoutSeconds = 30f;
        private const float DeferredRunningLobbyMemberRetrySeconds = 0.75f;
        private readonly Dictionary<ulong, DeferredRunningLobbyMember>
            deferredRunningLobbyMembers = new Dictionary<ulong, DeferredRunningLobbyMember>();
        private float nextDeferredRunningLobbyMemberRetryAt;

        internal sealed class LobbyMemberAdmissionContext
        {
            internal readonly SteamLobbyManager LobbyManager;
            internal readonly SteamP2PManager Transport;
            internal readonly CSteamID LobbyId;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly bool IsHost;

            internal LobbyMemberAdmissionContext(
                SteamLobbyManager lobbyManager,
                SteamP2PManager transport,
                CSteamID lobbyId,
                ActorOperationSessionBinding session,
                bool isHost)
            {
                LobbyManager = lobbyManager;
                Transport = transport;
                LobbyId = lobbyId;
                Session = session;
                IsHost = isHost;
            }
        }

        internal LobbyMemberAdmissionContext CaptureLobbyMemberAdmissionContext()
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
                return null;

            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            ActorOperationSessionRole requiredRole = isHost
                ? ActorOperationSessionRole.Host
                : ActorOperationSessionRole.Client;
            if (session == null || session.Role != requiredRole ||
                session.LobbyId != currentLobbyID.m_SteamID)
            {
                return null;
            }

            var context = new LobbyMemberAdmissionContext(
                this, transport, currentLobbyID, session, isHost);
            return IsLobbyMemberAdmissionContextCurrent(context) ? context : null;
        }

        internal bool IsLobbyMemberAdmissionContextBound(
            LobbyMemberAdmissionContext context) =>
            context != null && ReferenceEquals(context.LobbyManager, this) &&
            ReferenceEquals(SteamLobbyManager.Instance, this) &&
            isInLobby && isHost == context.IsHost &&
            currentLobbyID == context.LobbyId &&
            ReferenceEquals(SteamP2PManager.Instance, context.Transport) &&
            context.Transport != null &&
            ReferenceEquals(context.Transport.WorldEntryAdmissionSession,
                context.Session);

        internal bool IsLobbyMemberAdmissionContextCurrent(
            LobbyMemberAdmissionContext context)
        {
            if (!IsLobbyMemberAdmissionContextBound(context))
                return false;

            if (!context.Transport.IsCurrentWorldEntryAdmissionSession(
                    context.Session))
            {
                return false;
            }

            // Owner/session queries can invoke native callbacks. This final
            // check is deliberately passive and pins the role and both manager
            // instances to the original admission context.
            return IsLobbyMemberAdmissionContextBound(context);
        }

        // Keep the native/gameplay admission sequence in this focused partial
        // so boundary tests can execute the real callback ordering. The host
        // newcomer gate is intentionally scoped to the captured role/session;
        // clients still need to admit the rest of their frozen pre-game cohort.
        internal void AdmitLobbyMember(CSteamID member, string memberName)
        {
            if (HasCompletedHostPeerAdmission(member))
                return;
            LobbyMemberAdmissionContext admissionContext =
                CaptureLobbyMemberAdmissionContext();
            if (admissionContext == null)
            {
                RejectNewHostPeerDuringWorldEntry(member, memberName);
                return;
            }

            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out bool contextStillCurrent) || !contextStillCurrent)
            {
                if (contextStillCurrent)
                    SteamIdCharacterResolver.Revoke(member);
                return;
            }

            if (!SteamIdCharacterResolver.TryAdmit(
                    member,
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure handleFailure))
            {
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;

                pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
                validatedMemberCompatibility.Remove(member.m_SteamID);
                CoopMod.Logger.LogError(
                    $"[CharacterHandle] Refused lobby admission for " +
                    $"{member.m_SteamID}: {handleFailure}");
                const string rejection =
                    "Could not establish this player's Steam-ID character session.";
                if (admissionContext.IsHost)
                {
                    admissionContext.Transport.SendLobbyKick(member, rejection);
                    if (IsLobbyMemberAdmissionContextCurrent(admissionContext))
                        PostChatMessage(
                            $"[System] Rejected {memberName}: character admission failed.");
                }
                else
                {
                    RejectJoinAttempt(rejection, leaveLobby: true);
                }
                return;
            }

            // Compatibility is provisional until the full native/gameplay
            // publication sequence completes. A racing host Start must not
            // turn an in-flight newcomer into an exception to the freeze.
            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out contextStillCurrent) || !contextStillCurrent)
            {
                if (contextStillCurrent)
                    SteamIdCharacterResolver.Revoke(member);
                return;
            }

            CoopMod.Logger.LogInfo($"[LOBBY] {memberName} joined the lobby!");
            SessionLogContext.PeerJoined(member);

            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out contextStillCurrent) || !contextStillCurrent)
            {
                if (contextStillCurrent)
                    SessionLogContext.PeerLeft(member, "running_world_late_join");
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    SteamIdCharacterResolver.Revoke(member);
                return;
            }

            admissionContext.Transport.OnPeerEnteredLobby(member);

            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out contextStillCurrent) || !contextStillCurrent)
            {
                if (contextStillCurrent)
                    admissionContext.Transport.OnPeerLeftLobby(member);
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    SessionLogContext.PeerLeft(member, "running_world_late_join");
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    SteamIdCharacterResolver.Revoke(member);
                return;
            }

            RunningWorldJoinHostAdmissionState hostAdmissionState =
                admissionContext.IsHost
                    ? admissionContext.Transport.GetNewHostPeerLobbyAdmissionState()
                    : RunningWorldJoinHostAdmissionState.WaitingLobby;
            bool maySpawnGameplayAvatar = !MainGame.game_started ||
                admissionContext.Transport.CanPeerParticipateInActiveWorld(member);
            if (maySpawnGameplayAvatar &&
                (!admissionContext.IsHost ||
                 hostAdmissionState != RunningWorldJoinHostAdmissionState.RunningWorld))
                OnlineCoopManager.Instance?.HandlePeerEnteredLobby(member);

            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out contextStillCurrent) || !contextStillCurrent)
            {
                if (contextStillCurrent)
                    OnlineCoopManager.Instance?.HandlePeerLeftLobby(
                        member,
                        memberName);
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    admissionContext.Transport.OnPeerLeftLobby(member);
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    SessionLogContext.PeerLeft(member, "running_world_late_join");
                if (contextStillCurrent &&
                    IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    SteamIdCharacterResolver.Revoke(member);
                return;
            }

            CoopMod.Logger.LogInfo(
                $"[LOBBY] LobbyGUI.Instance: " +
                $"{(LobbyGUI.Instance != null ? "exists" : "null")}");
            if (LobbyGUI.Instance != null)
            {
                CoopMod.Logger.LogInfo(
                    $"[LOBBY] LobbyGUI.is_shown: {LobbyGUI.Instance.is_shown}");
                CoopMod.Logger.LogInfo(
                    $"[LOBBY] LobbyGUI.gameObject.activeSelf: " +
                    $"{LobbyGUI.Instance.gameObject.activeSelf}");
            }

            if (LobbyGUI.Instance != null &&
                LobbyGUI.Instance.gameObject.activeSelf)
            {
                CoopMod.Logger.LogInfo(
                    $"[LOBBY] Adding player avatar for {memberName}...");
                LobbyGUI.Instance.AddPlayerWithSteamID(memberName, member);
            }

            if (admissionContext.IsHost)
                RefreshLanAdvertisement();

            // UI/advertisement callbacks can reenter host Start. Recheck
            // immediately before publishing application eligibility.
            if (RejectNewHostPeerDuringWorldEntry(
                    member, memberName, admissionContext,
                    out contextStillCurrent) || !contextStillCurrent)
            {
                if (!contextStillCurrent ||
                    !IsLobbyMemberAdmissionContextBound(admissionContext))
                    return;
                LobbyGUI.Instance?.RemovePlayerBySteamID(member, memberName);
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;
                GraveyardKeeperCoop.Multiplayer.LobbyReadySystem.RemovePlayer(member);
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;
                OnlineCoopManager.Instance?.HandlePeerLeftLobby(
                    member,
                    memberName);
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;
                admissionContext.Transport.OnPeerLeftLobby(member);
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;
                SessionLogContext.PeerLeft(member, "running_world_late_join");
                if (!IsLobbyMemberAdmissionContextCurrent(admissionContext))
                    return;
                SteamIdCharacterResolver.Revoke(member);
                return;
            }

            // The immediately preceding scoped gate has already performed all
            // callback-capable status/owner checks and a passive local-open
            // proof. Do not introduce a new native query between that proof
            // and publication of the completed-admission marker.
            if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                return;

            admissionContext.Transport.MarkLobbyPeerAdmissionCompleted(member);
            // Only the host holds a composition, so a client's call changes nothing.
            // The member's heads notice goes to that member alone, once, on admission.
            Multiplayer.Operations.HostCommandComposition.TryAdmitMember(
                member.m_SteamID, admissionContext.Transport.SendHostCommandHeadsNotice);

            // The joining client waits on its join screen for this list before
            // publishing the lobby, so send it at admission rather than from
            // the host's lobby UI. A running-world join has no lobby panel to
            // fill and keeps its existing route.
            if (admissionContext.IsHost &&
                RunningWorldJoinAdmission.Readiness(GetLobbyData("status")) ==
                    LobbyJoinStatusReadiness.Waiting)
                HostSaveListSync.HostSendCurrentListTo(member);

            PostChatMessage($"[System] {memberName} joined the lobby!");
        }

        internal bool RejectNewHostPeerDuringWorldEntry(
            CSteamID member,
            string memberName,
            LobbyMemberAdmissionContext context,
            out bool contextStillCurrent)
        {
            contextStillCurrent = false;
            if (context == null || member == CSteamID.Nil)
                return false;

            if (!context.IsHost)
            {
                contextStillCurrent =
                    IsLobbyMemberAdmissionContextCurrent(context);
                return false;
            }

            RunningWorldJoinHostAdmissionState admission =
                context.Transport.GetNewHostPeerLobbyAdmissionState();
            // GetNewHostPeerLobbyAdmissionState performs callback-capable native
            // status/owner queries and a final passive session proof. Only a
            // passive context check follows it here.
            contextStillCurrent = IsLobbyMemberAdmissionContextBound(context);
            if (!contextStillCurrent)
                return false;

            if (admission == RunningWorldJoinHostAdmissionState.WaitingLobby ||
                admission == RunningWorldJoinHostAdmissionState.RunningWorld)
            {
                deferredRunningLobbyMembers.Remove(member.m_SteamID);
                return false;
            }

            if (admission == RunningWorldJoinHostAdmissionState.Loading)
            {
                if (!deferredRunningLobbyMembers.ContainsKey(member.m_SteamID))
                {
                    deferredRunningLobbyMembers[member.m_SteamID] =
                        new DeferredRunningLobbyMember
                        {
                            Name = memberName,
                            ExpiresAt = UnityEngine.Time.realtimeSinceStartup +
                                DeferredRunningLobbyMemberTimeoutSeconds
                        };
                }
                return true;
            }

            pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
            validatedMemberCompatibility.Remove(member.m_SteamID);
            bool sent = context.Transport.SendLobbyKick(
                member,
                RunningWorldJoinAdmission.HostNotReadyMessage);
            CoopMod.Logger.LogWarning(
                $"[LOBBY] Rejected new peer {memberName} ({member}) because the " +
                $"host cannot validate a safe lobby admission; kick_sent={sent}");
            contextStillCurrent = IsLobbyMemberAdmissionContextBound(context);
            return true;
        }

        internal void ResumeDeferredRunningPeerAdmissions()
        {
            if (deferredRunningLobbyMembers.Count == 0)
                return;

            LobbyMemberAdmissionContext admissionContext =
                CaptureLobbyMemberAdmissionContext();
            if (admissionContext == null || !admissionContext.IsHost ||
                !IsLobbyMemberAdmissionContextBound(admissionContext))
                return;

            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < nextDeferredRunningLobbyMemberRetryAt)
                return;

            SteamP2PManager transport = admissionContext.Transport;
            RunningWorldJoinHostAdmissionState state =
                transport.GetNewHostPeerLobbyAdmissionState();
            if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                return;
            nextDeferredRunningLobbyMemberRetryAt =
                now + DeferredRunningLobbyMemberRetrySeconds;

            if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                return;
            if (state == RunningWorldJoinHostAdmissionState.WaitingLobby ||
                state == RunningWorldJoinHostAdmissionState.RunningWorld)
            {
                var ready = new List<KeyValuePair<ulong, DeferredRunningLobbyMember>>(
                    deferredRunningLobbyMembers);
                for (int i = 0; i < ready.Count; i++)
                {
                    ulong id = ready[i].Key;
                    if (!deferredRunningLobbyMembers.TryGetValue(id,
                            out DeferredRunningLobbyMember current) ||
                        !ReferenceEquals(current, ready[i].Value) ||
                        !IsLobbyMemberAdmissionContextBound(admissionContext))
                        continue;
                    deferredRunningLobbyMembers.Remove(id);
                    if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                        return;
                    // A member deferred after its compatibility was validated is
                    // still marked validated, and validation skips a validated
                    // member, so the retry would never admit it. A deferred member
                    // was not admitted, so the mark is stale: validate it again,
                    // which admits it once the checks pass.
                    if (!HasCompletedHostPeerAdmission(new CSteamID(id)))
                        validatedMemberCompatibility.Remove(id);
                    ValidateOrQueueLobbyMember(new CSteamID(id), current.Name,
                        preserveDeadline: true);
                    if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                        return;
                }
                return;
            }

            if (state != RunningWorldJoinHostAdmissionState.Unavailable)
            {
                if (state != RunningWorldJoinHostAdmissionState.Loading)
                    return;
            }
            var expired = new List<KeyValuePair<ulong, DeferredRunningLobbyMember>>();
            foreach (KeyValuePair<ulong, DeferredRunningLobbyMember> pair in
                deferredRunningLobbyMembers)
                if (now >= pair.Value.ExpiresAt)
                    expired.Add(pair);
            for (int i = 0; i < expired.Count; i++)
            {
                ulong id = expired[i].Key;
                DeferredRunningLobbyMember captured = expired[i].Value;
                if (!deferredRunningLobbyMembers.TryGetValue(id,
                        out DeferredRunningLobbyMember current) ||
                    !ReferenceEquals(captured, current) ||
                    !IsLobbyMemberAdmissionContextBound(admissionContext))
                    continue;
                deferredRunningLobbyMembers.Remove(id);
                if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                    return;
                pendingMemberCompatibilityChecks.Remove(id);
                validatedMemberCompatibility.Remove(id);
                transport.SendLobbyKick(new CSteamID(id),
                    RunningWorldJoinAdmission.HostNotReadyMessage);
                if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                    return;
                PostChatMessage(
                    $"[System] Could not admit {captured.Name}: " +
                    RunningWorldJoinAdmission.HostNotReadyMessage);
                if (!IsLobbyMemberAdmissionContextBound(admissionContext))
                    return;
            }
        }

        internal bool IsHostAcceptingNewPeerBeforeWorldEntry()
        {
            if (!isHost || !isInLobby || MainGame.game_started)
                return false;

            return SteamP2PManager.Instance?.CanAdmitNewHostPeerBeforeWorldEntry == true;
        }

        internal bool RejectNewHostPeerDuringWorldEntry(
            CSteamID member,
            string memberName,
            bool alreadyAdmitted = false)
        {
            // Existing complete admissions ignore delayed duplicate member and
            // Hello callbacks. Client-side frozen-peer admission has no host
            // newcomer veto, but still gets its scoped context check in the
            // actual AdmitLobbyMember path.
            if (!isHost || member == CSteamID.Nil || alreadyAdmitted)
                return false;

            LobbyMemberAdmissionContext context =
                CaptureLobbyMemberAdmissionContext();
            if (context == null)
                return true;

            bool contextStillCurrent;
            bool rejected = RejectNewHostPeerDuringWorldEntry(
                member, memberName, context, out contextStillCurrent);
            return rejected || !contextStillCurrent;
        }

        /// <summary>
        /// Drops a departed member's admission records: its deferred running-world
        /// admission, its pending compatibility check and its validated
        /// compatibility. The visible leave calls this directly, and the silent-loss
        /// path calls it right after the shared release, so a member that Steam
        /// still lists after a silent loss is no longer compatibility-validated.
        /// The lobby-data handler re-checks only members it still tracks, so a
        /// later metadata update cannot admit that member again. An admission
        /// rollback must not call it: a member whose admission was only deferred
        /// keeps its deferred admission for the retry.
        /// </summary>
        internal void ForgetDepartedMember(CSteamID member)
        {
            deferredRunningLobbyMembers.Remove(member.m_SteamID);
            pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
            validatedMemberCompatibility.Remove(member.m_SteamID);
        }

        internal bool HasCompletedHostPeerAdmission(CSteamID member) =>
            SteamP2PManager.Instance?.HasCompletedLobbyPeerAdmission(member) == true;

    }
}
