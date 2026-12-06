using System;
using System.Collections;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        // The campaign-record owner is installed only in the product build; source-linked
        // world-entry tests can omit it while retaining the same lifecycle call site.
        partial void PrepareCampaignRecordsBeforeWorldEntryRelease(
            WorldEntryLoadAttempt attempt, ref bool ready, ref string waitingFor);

        private object worldEntryCycle;
        private WorldEntryLoadAttempt worldEntryAttempt;
        // Resetting native/UI state must not grant the same accepted object a
        // second native load. Session admission lives in the transport.
        private WorldEntryLoadAttempt lastStartedWorldEntryAttempt;
        private WorldEntryWarmupTimer warmupTimer;
        // The two waits that used to be unbounded: for every expected peer to
        // answer, and for the host's release. See WorldEntryWaitBudget.
        private WorldEntryWarmupTimer readyWaitTimer;
        private WorldEntryWarmupTimer releaseWaitTimer;
        private bool localWorldEntryPrepared;
        private bool worldEntryFailed;
        private bool worldEntryFinishStarted;
        private string pendingWorldEntryFailure;
        private CSteamID worldEntryLobby;
        private CSteamID worldEntryHost;
        private CSteamID worldEntryLocal;
        private readonly HashSet<CSteamID> worldEntryRoster = new HashSet<CSteamID>();
        // The host's accepted Prepared reports of this attempt, one slot per frozen-
        // roster member in roster order (the position is the identity, so nothing
        // per peer outlives the attempt). A slot is filled once, after its report
        // matched what the host expects of that member; a repeat must equal it.
        private WorldEntryInstalledReceipt[] preparedReceiptSlots;

        internal object CurrentWorldEntryCycle => worldEntryCycle;
        internal WorldEntryLoadAttempt CurrentWorldEntryAttempt =>
            worldEntryAttempt;
        internal bool IsLocalPlayerReadyForReleasedNativeFailure =>
            localPlayerReady;

        internal bool OwnsNativeWorldEntryCycle(object cycle,
            WorldEntryLoadAttempt attempt) =>
            ReferenceEquals(GameLoadSync.Instance, this) && cycle != null &&
            ReferenceEquals(worldEntryCycle, cycle) && attempt != null &&
            ReferenceEquals(worldEntryAttempt, attempt) && !worldEntryFailed;

        internal bool IsCurrentNativeReadOwner(object cycle,
            WorldEntryLoadAttempt attempt) =>
            ReferenceEquals(GameLoadSync.Instance, this) &&
            ReferenceEquals(worldEntryCycle, cycle) && cycle != null &&
            ReferenceEquals(worldEntryAttempt, attempt) && attempt != null &&
            isWaitingForSync && !worldEntryFailed;

        private void ResetWorldEntryPreparation(
            bool preserveActiveCampaignEnrollment = false)
        {
            RetireLocalConversionReadCycleForReset(
                worldEntryCycle, worldEntryAttempt);
            NativeBootstrapFailureLease.RetireForCycle(this, worldEntryCycle,
                worldEntryAttempt);
            warmupTimer?.Cancel();
            warmupTimer = null;
            readyWaitTimer?.Cancel();
            readyWaitTimer = null;
            releaseWaitTimer?.Cancel();
            releaseWaitTimer = null;
            worldEntryCycle = null;
            worldEntryAttempt = null;
            if (preserveActiveCampaignEnrollment)
                RetireNativeStartupIntroRegistrationForCycleReset();
            else
                RetireNativeStartupEnrollmentForLifecycleTeardown();
            localWorldEntryPrepared = false;
            worldEntryFailed = false;
            worldEntryFinishStarted = false;
            pendingWorldEntryFailure = null;
            postLoadWarmupInProgress = false;
            worldEntryRoster.Clear();
            preparedReceiptSlots = null;
        }

        private bool BeginWorldEntryPreparation(WorldEntryLoadAttempt attempt,
            object previousCycle)
        {
            if (attempt == null || ReferenceEquals(attempt, lastStartedWorldEntryAttempt))
                return false;
            worldEntryAttemptGeneration++;
            ResetWorldEntryPreparation(preserveActiveCampaignEnrollment: true);
            lastStartedWorldEntryAttempt = attempt;
            worldEntryCycle = new object();
            worldEntryAttempt = attempt;
            expectedPlayerCount = attempt.Roster.Count;
            worldEntryLocal = SteamUser.GetSteamID();
            worldEntryLobby = new CSteamID(attempt.LobbyId);
            worldEntryHost = new CSteamID(attempt.HostSteamId);
            if (worldEntryLobby == CSteamID.Nil || worldEntryLocal == CSteamID.Nil ||
                worldEntryHost == CSteamID.Nil || expectedPlayerCount < 1 || expectedPlayerCount > 4)
                return false;

            foreach (ulong steamId in attempt.Roster)
            {
                CSteamID member = new CSteamID(steamId);
                if (member == CSteamID.Nil || !worldEntryRoster.Add(member))
                    return false;
            }
            bool rosterCurrent = worldEntryRoster.Contains(worldEntryLocal) &&
                worldEntryRoster.Contains(worldEntryHost) && IsWorldEntryRosterCurrent();
            if (!rosterCurrent) return false;

            // A same-world pair reset creates a new short cycle, but the
            // enrolled source can remain live. Rebind only after the exact
            // successor roster is accepted; the old Intro registration was
            // already retired above and is never copied forward.
            if (previousCycle != null)
                TryCarryNativeStartupEnrollmentToPreparedPair(previousCycle,
                    worldEntryCycle, attempt);
            return IsCurrentWorldEntryCycle(worldEntryCycle) &&
                ReferenceEquals(worldEntryAttempt, attempt);
        }

        private bool IsWorldEntryRosterCurrent()
        {
            object cycle = worldEntryCycle;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            var roster = new HashSet<CSteamID>(worldEntryRoster);
            CSteamID expectedLobby = worldEntryLobby;
            CSteamID expectedHost = worldEntryHost;
            CSteamID expectedLocal = worldEntryLocal;
            var lobby = SteamLobbyManager.Instance;
            var transport = SteamP2PManager.Instance;
            int liveMemberCount = lobby?.GetLobbyMemberCount() ?? 0;
            if (!IsCurrentWorldEntryCycle(cycle) || attempt == null || transport == null || roster.Count == 0 ||
                lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID != expectedLobby ||
                lobby.GetLobbyOwner() != expectedHost ||
                SteamUser.GetSteamID() != expectedLocal ||
                liveMemberCount < roster.Count || liveMemberCount < 1 ||
                liveMemberCount > 4)
                return false;
            var current = new HashSet<CSteamID>();
            for (int i = 0; i < liveMemberCount; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(expectedLobby, i);
                if (member == CSteamID.Nil || !current.Add(member))
                    return false;
            }
            bool identitiesMatch = lobby.IsInLobby && lobby.CurrentLobbyID == expectedLobby &&
                lobby.GetLobbyOwner() == expectedHost && SteamUser.GetSteamID() == expectedLocal &&
                lobby.GetLobbyMemberCount() == liveMemberCount;
            // Transport performs the final callback-y session/owner/roster
            // validation. Only passive local identity checks follow it here.
            bool attemptCurrent = identitiesMatch && transport.IsCurrentWorldEntryAttempt(attempt);
            return IsCurrentWorldEntryCycle(cycle) && ReferenceEquals(worldEntryAttempt, attempt) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID == expectedLobby &&
                attemptCurrent && lobby.GetLobbyMemberCount() == liveMemberCount &&
                current.IsSupersetOf(roster);
        }

        private bool IsCurrentWorldEntryCycle(object cycle) =>
            cycle != null && ReferenceEquals(cycle, worldEntryCycle) && !worldEntryFailed;

        // H2's released-world cleanup is optional in source-linked WorldEntry
        // consumers. When linked, only the exact captured release owner may
        // suppress the legacy global fallback.
        partial void TryHandleReleasedNativeWorldEntryFailure(string reason,
            object cycle, WorldEntryLoadAttempt attempt, ref bool ownerMatched);

        internal bool TryHandleReleasedNativeWorldEntryFailureIfOwned(
            string reason, object cycle, WorldEntryLoadAttempt attempt)
        {
            bool ownerMatched = false;
            TryHandleReleasedNativeWorldEntryFailure(reason, cycle, attempt,
                ref ownerMatched);
            return ownerMatched;
        }

        // The H2 entrant route is optional in source-linked WorldEntry
        // consumers. Before native handoff no native continuation exists to
        // capture a deferred teardown, so only the exact registered entrant
        // owner may replace the wait with its own staged cleanup.
        partial void TryHandlePreHandoffEntrantWorldEntryFailure(string reason,
            object cycle, WorldEntryLoadAttempt attempt, ref bool ownerMatched);

        internal bool TryHandlePreHandoffEntrantWorldEntryFailureIfOwned(
            string reason, object cycle, WorldEntryLoadAttempt attempt)
        {
            bool ownerMatched = false;
            TryHandlePreHandoffEntrantWorldEntryFailure(reason, cycle, attempt,
                ref ownerMatched);
            return ownerMatched;
        }

        public bool IsWaitingForAttempt(WorldEntryLoadAttempt attempt) =>
            isWaitingForSync && !worldEntryFailed && attempt != null &&
            ReferenceEquals(worldEntryAttempt, attempt);

        public void NotifyLocalPlayerReady()
        {
            object cycle = worldEntryCycle;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (!isWaitingForSync || worldEntryFailed || localPlayerReady)
                return;
            localPlayerReady = true;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("The accepted load attempt or lobby changed while loading.", cycle);
                return;
            }
            SteamP2PManager.Instance?.BroadcastReadyToPlay(attempt);
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            // Start the bounded wait for the rest of the roster. A solo host has
            // nobody to wait for, and the post-load warmup still covers its own
            // setup.
            if (expectedPlayerCount > 1 && readyWaitTimer == null)
            {
                readyWaitTimer = new WorldEntryWarmupTimer(
                    Time.realtimeSinceStartup, WorldEntryWaitBudget.ReadySeconds, 0d);
            }
            if (!PollWorldEntryWaits(cycle)) return;
            UpdateStatusText($"Waiting For Players ({GetReadyCount()}/{expectedPlayerCount})");
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            CheckAllPlayersReady();
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            TryStartWorldEntryWarmup();
        }

        private void OnRemotePlayerReady(CSteamID playerID, WorldEntryLoadAttempt attempt)
        {
            object cycle = worldEntryCycle;
            if (!isWaitingForSync || worldEntryFailed || playerID == worldEntryLocal ||
                attempt == null || !ReferenceEquals(attempt, worldEntryAttempt) ||
                !worldEntryRoster.Contains(playerID))
                return;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("The accepted load attempt or lobby changed while loading.", cycle);
                return;
            }
            if (!PollWorldEntryWaits(cycle)) return;
            readyPlayers.Add(playerID);
            // Seal a timely answer now, not during a later frame after the
            // deadline. Conversely a late packet cannot rescue an expired wait.
            if (!PollWorldEntryWaits(cycle)) return;
            UpdateStatusText($"Waiting For Players ({GetReadyCount()}/{expectedPlayerCount})");
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            CheckAllPlayersReady();
        }

        private int GetReadyCount() => readyPlayers.Count + (localPlayerReady ? 1 : 0);

        private void CheckAllPlayersReady()
        {
            object cycle = worldEntryCycle;
            if (!isWaitingForSync || worldEntryFailed || !localPlayerReady ||
                GetReadyCount() != expectedPlayerCount || !IsLocalLobbyHost() ||
                worldEntryPrepareSent)
                return;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("The lobby changed while loading. Please recreate the lobby.", cycle);
                return;
            }
            worldEntryPrepareSent = true;
            SendWorldEntryPrepare();
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            TryStartWorldEntryWarmup();
        }

        private void OnWorldEntryBarrier(CSteamID senderID, WorldEntryLoadAttempt attempt,
            WorldEntryBarrierPhase phase)
        {
            object cycle = worldEntryCycle;
            if (!isWaitingForSync || worldEntryFailed || worldEntryFinishStarted ||
                attempt == null || !ReferenceEquals(attempt, worldEntryAttempt) ||
                !worldEntryRoster.Contains(senderID) || senderID == worldEntryLocal)
                return;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("A required player left or the lobby changed while loading.", cycle);
                return;
            }
            if (!PollWorldEntryWaits(cycle)) return;
            if (phase == WorldEntryBarrierPhase.Prepared)
            {
                if (IsLocalLobbyHost() && worldEntryPrepareSent && readyPlayers.Contains(senderID))
                {
                    // A report counts only with the receipt it carries, and only when
                    // that receipt equals what the host expects of this member.
                    if (!AcceptPreparedReceipt(senderID, attempt, cycle)) return;
                    preparedPlayers.Add(senderID);
                    TryReleaseWorldEntryBarrier();
                }
                return;
            }
            // Missing/reassigned ownership is never permission to accept a phase.
            if (worldEntryHost == CSteamID.Nil || senderID != worldEntryHost || IsLocalLobbyHost())
                return;
            if (phase == WorldEntryBarrierPhase.Prepare)
            {
                worldEntryPrepareReceived = true;
                if (!PollWorldEntryWaits(cycle)) return;
                if (releaseWaitTimer == null)
                {
                    releaseWaitTimer = new WorldEntryWarmupTimer(
                        Time.realtimeSinceStartup, WorldEntryWaitBudget.ReleaseSeconds, 0d);
                }
                TryStartWorldEntryWarmup();
                if (!IsCurrentWorldEntryCycle(cycle)) return;
                if (localWorldEntryPrepared)
                    SendWorldEntryPrepared();
            }
            else if (phase == WorldEntryBarrierPhase.Release &&
                localPlayerReady && worldEntryPrepareReceived && localWorldEntryPrepared)
            {
                AllPlayersReady();
            }
        }

        private void TickWorldEntryBarrier()
        {
            object cycle = worldEntryCycle;
            if (!isWaitingForSync || worldEntryFailed || worldEntryFinishStarted)
                return;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("A required player left or the lobby changed while loading.", cycle);
                return;
            }
            TryStartWorldEntryWarmup();
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            if (!PollWorldEntryWaits(cycle)) return;
            if (Time.realtimeSinceStartup < nextWorldEntryBarrierRetryAt)
                return;
            if (IsLocalLobbyHost() && worldEntryPrepareSent && !worldEntryReleaseSent)
                SendWorldEntryPrepare();
            else if (!IsLocalLobbyHost() && worldEntryPrepareReceived && localWorldEntryPrepared)
                SendWorldEntryPrepared();
        }

        private void SendWorldEntryPrepare()
        {
            object cycle = worldEntryCycle;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (!IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("The accepted load attempt or lobby changed before preparation.", cycle);
                return;
            }
            nextWorldEntryBarrierRetryAt = Time.realtimeSinceStartup + WorldEntryBarrierRetrySeconds;
            if (releaseWaitTimer == null)
            {
                releaseWaitTimer = new WorldEntryWarmupTimer(
                    Time.realtimeSinceStartup, WorldEntryWaitBudget.ReleaseSeconds, 0d);
            }
            SteamP2PManager.Instance?.BroadcastWorldEntryBarrier(attempt, WorldEntryBarrierPhase.Prepare);
        }

        private void SendWorldEntryPrepared()
        {
            object cycle = worldEntryCycle;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (!localWorldEntryPrepared || !IsPostLoadWarmupReady(out string waitingFor) ||
                !IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("Local player setup changed before world entry.", cycle);
                return;
            }
            // Say what this peer installed: its checkpoint revision and the digest of
            // its own record in it. A typed enrollment that cannot be read is a
            // failure, never a report of "no campaign".
            if (!TryReadLocalWorldEntryReceipt(attempt, out WorldEntryInstalledReceipt receipt,
                    out string unavailable))
            {
                FailWorldEntry("Could not read the installed campaign checkpoint (" + unavailable +
                    "). Please recreate the lobby and try again.", cycle);
                return;
            }
            nextWorldEntryBarrierRetryAt = Time.realtimeSinceStartup + WorldEntryBarrierRetrySeconds;
            SteamP2PManager.Instance?.SendWorldEntryPreparedToHost(attempt, receipt);
        }

        private void TryReleaseWorldEntryBarrier()
        {
            object cycle = worldEntryCycle;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (!isWaitingForSync || worldEntryFailed || !IsLocalLobbyHost() ||
                !worldEntryPrepareSent || worldEntryReleaseSent || !localWorldEntryPrepared ||
                preparedPlayers.Count + 1 != expectedPlayerCount)
                return;
            if (!PollWorldEntryWaits(cycle)) return;
            // Nobody is released until every frozen-roster member's receipt still
            // equals what the host expects of that member.
            if (!VerifyPreparedReceiptsBeforeRelease(attempt, cycle)) return;
            if (!IsPostLoadWarmupReady(out string waitingFor) || !IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("Player setup changed before world entry.", cycle);
                return;
            }
            worldEntryReleaseSent = true;
            CoopMod.Logger.LogInfo("[GameLoadSync] All required players finished setup; releasing world entry");
            SteamP2PManager.Instance?.BroadcastWorldEntryBarrier(
                attempt, WorldEntryBarrierPhase.Release, reliableFallback: true);
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            AllPlayersReady();
        }

        // Optional hooks keep ordinary source-linked world-entry harnesses
        // independent of the typed-campaign enrollment; the product build supplies
        // them in GameLoadSync.WorldEntryReceipt.cs.
        //
        // What this peer installed. Left untouched it reports no campaign; a reason
        // in unavailable fails the attempt (a typed enrollment that cannot be read
        // must never be reported as "no campaign").
        partial void ReadLocalWorldEntryReceiptCore(WorldEntryLoadAttempt attempt,
            ref WorldEntryInstalledReceipt receipt, ref string unavailable);

        // What the host expects of one member: the host's installed revision with the
        // digest of that member's record in it. Left untouched, the route has no typed
        // baseline to compare; a reason in unavailable fails the attempt.
        partial void ReadExpectedWorldEntryReceiptCore(WorldEntryLoadAttempt attempt,
            ulong member, ref WorldEntryInstalledReceipt expected, ref string unavailable);

        private bool TryReadLocalWorldEntryReceipt(WorldEntryLoadAttempt attempt,
            out WorldEntryInstalledReceipt receipt, out string unavailable)
        {
            WorldEntryInstalledReceipt read = null;
            string reason = null;
            ReadLocalWorldEntryReceiptCore(attempt, ref read, ref reason);
            receipt = read ?? WorldEntryInstalledReceipt.NoCampaign;
            unavailable = reason;
            return string.IsNullOrEmpty(reason);
        }

        /// <summary>
        /// Judges one reported receipt against the host's expectation for exactly
        /// that member. Returns null to accept, or the abort reason. A route with no
        /// typed baseline on the host has nothing to compare and accepts; a typed
        /// route whose expectation cannot be read refuses, because an unreadable
        /// expectation must not become permission to release.
        /// </summary>
        private string JudgeWorldEntryReceipt(CSteamID member, WorldEntryLoadAttempt attempt,
            WorldEntryInstalledReceipt reported)
        {
            WorldEntryInstalledReceipt expected = null;
            string unavailable = null;
            ReadExpectedWorldEntryReceiptCore(attempt, member.m_SteamID, ref expected, ref unavailable);
            if (!string.IsNullOrEmpty(unavailable))
                return "The host could not check what " + DescribeWorldEntryMember(member) +
                    " installed (" + unavailable + "). Please recreate the lobby and try again.";
            if (expected == null) return null;
            WorldEntryReceiptMismatch mismatch = WorldEntryReceiptCheck.Compare(expected, reported);
            if (mismatch == WorldEntryReceiptMismatch.None) return null;
            CoopMod.Logger.LogError("[GameLoadSync] " + DescribeWorldEntryMember(member) +
                " reported " + (reported == null ? "nothing" : reported.Describe()) +
                " but the host expects " + expected.Describe());
            return DescribeWorldEntryMember(member) + " " +
                WorldEntryReceiptCheck.Describe(mismatch) +
                ". Please recreate the lobby and try again.";
        }

        private bool AcceptPreparedReceipt(CSteamID sender, WorldEntryLoadAttempt attempt, object cycle)
        {
            int slot = WorldEntryReceiptSlots.IndexOf(attempt, sender.m_SteamID);
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (slot < 0 || transport == null ||
                !transport.TryGetWorldEntryPreparedReceipt(sender, attempt,
                    out WorldEntryInstalledReceipt reported))
            {
                FailWorldEntry(DescribeWorldEntryMember(sender) + " " +
                    WorldEntryReceiptCheck.Describe(WorldEntryReceiptMismatch.Unreported) +
                    ". Please recreate the lobby and try again.", cycle);
                return false;
            }

            if (preparedReceiptSlots == null || preparedReceiptSlots.Length != attempt.Roster.Count)
                preparedReceiptSlots = new WorldEntryInstalledReceipt[attempt.Roster.Count];
            WorldEntryInstalledReceipt held = preparedReceiptSlots[slot];
            if (held != null)
            {
                // A retry repeats the report it already made. A different one means
                // the member changed what it installed after saying it was ready.
                if (held.Equals(reported)) return true;
                FailWorldEntry(DescribeWorldEntryMember(sender) +
                    " changed what it installed after reporting ready." +
                    " Please recreate the lobby and try again.", cycle);
                return false;
            }

            string refusal = JudgeWorldEntryReceipt(sender, attempt, reported);
            if (refusal != null)
            {
                FailWorldEntry(refusal, cycle);
                return false;
            }
            preparedReceiptSlots[slot] = reported;
            return IsCurrentWorldEntryCycle(cycle);
        }

        /// <summary>
        /// The release decision's own check: every remote member of the frozen
        /// roster holds an accepted receipt, and each still equals what the host
        /// expects of that member now. Fails the attempt otherwise; the roster is
        /// never shrunk to a subset that matches.
        /// </summary>
        private bool VerifyPreparedReceiptsBeforeRelease(WorldEntryLoadAttempt attempt, object cycle)
        {
            for (int i = 0; i < attempt.Roster.Count; i++)
            {
                CSteamID member = new CSteamID(attempt.Roster[i]);
                if (member == worldEntryLocal) continue;
                WorldEntryInstalledReceipt accepted =
                    preparedReceiptSlots != null && i < preparedReceiptSlots.Length
                        ? preparedReceiptSlots[i]
                        : null;
                string refusal = accepted == null
                    ? DescribeWorldEntryMember(member) + " " +
                      WorldEntryReceiptCheck.Describe(WorldEntryReceiptMismatch.Unreported) +
                      ". Please recreate the lobby and try again."
                    : JudgeWorldEntryReceipt(member, attempt, accepted);
                if (refusal == null) continue;
                FailWorldEntry(refusal, cycle);
                return false;
            }
            return IsCurrentWorldEntryCycle(cycle);
        }

        private string DescribeWorldEntryMember(CSteamID member)
        {
            string name = SteamFriends.GetFriendPersonaName(member);
            return string.IsNullOrEmpty(name) ? member.m_SteamID.ToString() : name;
        }

        private bool IsLocalLobbyHost() =>
            worldEntryHost != CSteamID.Nil && worldEntryHost == worldEntryLocal;

        /// <summary>
        /// The two waits that precede the local post-load warmup, each bounded by
        /// <see cref="WorldEntryWaitBudget"/>. A wait that expires fails this peer's
        /// own attempt with a reason naming the phase, and for the host the peers
        /// that never answered, instead of leaving the barrier waiting forever for a
        /// peer that stopped answering. That is the documented contract: a required
        /// timeout aborts the load cycle or restarts it with a new frozen roster, and
        /// never silently shrinks the roster into simulation. Returns false when the
        /// attempt ended.
        /// </summary>
        private bool PollWorldEntryWaits(object cycle)
        {
            double now = Time.realtimeSinceStartup;
            if (readyWaitTimer != null)
            {
                bool answered = IsLocalLobbyHost()
                    ? GetReadyCount() == expectedPlayerCount
                    : worldEntryPrepareReceived;
                if (readyWaitTimer.Poll(now, answered) == WorldEntryWarmupStatus.Failed)
                {
                    FailWorldEntry(IsLocalLobbyHost()
                        ? "A required player did not report ready in time" +
                          DescribeMissingPlayers(worldEntryRoster, readyPlayers) +
                          ". Please recreate the lobby and try again."
                        : "The host did not start world entry in time. " +
                          "Please recreate the lobby and try again.", cycle);
                    return false;
                }
            }

            if (releaseWaitTimer != null)
            {
                bool released = IsLocalLobbyHost() ? worldEntryReleaseSent : worldEntryFinishStarted;
                if (releaseWaitTimer.Poll(now, released) == WorldEntryWarmupStatus.Failed)
                {
                    FailWorldEntry(IsLocalLobbyHost()
                        ? "A required player did not finish setup in time" +
                          DescribeMissingPlayers(worldEntryRoster, preparedPlayers) +
                          ". Please recreate the lobby and try again."
                        : "The host did not release world entry in time. " +
                          "Please recreate the lobby and try again.", cycle);
                    return false;
                }
            }

            return IsCurrentWorldEntryCycle(cycle);
        }

        /// <summary>
        /// Names the expected peers that never answered, so a host-side timeout says
        /// who it was waiting for instead of only that something timed out.
        /// </summary>
        private string DescribeMissingPlayers(HashSet<CSteamID> roster, HashSet<CSteamID> answered)
        {
            var missing = new List<string>();
            foreach (CSteamID member in roster)
            {
                if (member == worldEntryLocal || answered.Contains(member))
                    continue;
                string name = SteamFriends.GetFriendPersonaName(member);
                missing.Add(string.IsNullOrEmpty(name)
                    ? member.m_SteamID.ToString()
                    : name);
            }

            return missing.Count == 0 ? string.Empty : " (" + string.Join(", ", missing) + ")";
        }

        private void TryStartWorldEntryWarmup()
        {
            if (!isWaitingForSync || worldEntryFailed || !localPlayerReady ||
                postLoadWarmupInProgress || localWorldEntryPrepared ||
                !(IsLocalLobbyHost() ? worldEntryPrepareSent : worldEntryPrepareReceived))
                return;
            postLoadWarmupInProgress = true;
            object cycle = worldEntryCycle;
            warmupTimer = new WorldEntryWarmupTimer(Time.realtimeSinceStartup,
                PostLoadWarmupTimeoutSeconds, PostLoadWarmupSettleSeconds);
            StartCoroutine(PrepareLocalWorldEntry(cycle, warmupTimer));
        }

        private IEnumerator PrepareLocalWorldEntry(object cycle, WorldEntryWarmupTimer timer)
        {
            string lastStatus = null;
            while (IsCurrentWorldEntryCycle(cycle) && isWaitingForSync)
            {
                if (!IsWorldEntryRosterCurrent())
                {
                    FailWorldEntry("A required player left or the lobby changed while loading.", cycle);
                    yield break;
                }
                bool ready = IsPostLoadWarmupReady(out string waitingFor);
                if (!IsCurrentWorldEntryCycle(cycle)) yield break;
                if (ready && !MainGame.game_started)
                    PrepareCampaignRecordsBeforeWorldEntryRelease(
                        worldEntryAttempt, ref ready, ref waitingFor);
                if (!IsCurrentWorldEntryCycle(cycle)) yield break;
                string status = ready ? "Preparing World Entry" : waitingFor;
                if (status != lastStatus)
                {
                    UpdateStatusText(status, log: false);
                    lastStatus = status;
                }
                // UI/native callbacks must not complete an obsolete load attempt.
                if (!IsCurrentWorldEntryCycle(cycle))
                    yield break;
                WorldEntryWarmupStatus result = timer.Poll(Time.realtimeSinceStartup, ready);
                if (result == WorldEntryWarmupStatus.Ready)
                {
                    postLoadWarmupInProgress = false;
                    localWorldEntryPrepared = true;
                    if (IsLocalLobbyHost()) TryReleaseWorldEntryBarrier();
                    else SendWorldEntryPrepared();
                    yield break;
                }
                if (result == WorldEntryWarmupStatus.Failed)
                {
                    FailWorldEntry("Player setup timed out. " + status + ". Please recreate the lobby and try again.", cycle);
                    yield break;
                }
                if (result == WorldEntryWarmupStatus.Cancelled)
                    yield break;
                yield return null;
            }
        }

        private bool IsPostLoadWarmupReady(out string waitingFor)
        {
            object cycle = worldEntryCycle;
            var roster = new HashSet<CSteamID>(worldEntryRoster);
            CSteamID local = worldEntryLocal;
            waitingFor = "Loading The Local Keeper";
            var game = MainGame.me;
            var save = game?.save;
            var player = game?.player;
            if (save == null || player == null)
                return false;
            int expectedRemote = Math.Max(0, expectedPlayerCount - 1);
            if (expectedRemote == 0)
                return IsCurrentWorldEntryCycle(cycle);
            var transport = SteamP2PManager.Instance;
            if (transport == null)
            {
                waitingFor = "Connecting Required Players";
                return false;
            }
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled)
            {
                waitingFor = "Starting Online Session";
                return false;
            }
            var avatars = new Dictionary<CSteamID, object>();
            var requiredRemotePeers = new List<CSteamID>();
            foreach (CSteamID peer in roster)
            {
                if (peer == local) continue;
                requiredRemotePeers.Add(peer);
                var avatar = online.GetRemotePlayer(peer);
                if (avatar == null)
                {
                    waitingFor = "Spawning Required Remote Keepers";
                    return false;
                }
                avatars.Add(peer, avatar);
            }
            var cosmetics = CosmeticsSync.Instance;
            if (cosmetics == null ||
                !cosmetics.IsLoadingSynchronizationReady(
                    requiredRemotePeers, out int received))
            {
                waitingFor = "Synchronizing Keeper Appearances";
                return false;
            }
            // Quest/technology/world caches currently depend on game_started.
            // Their authenticated baseline ACKs need a separate bootstrap path.
            foreach (var pair in avatars)
            {
                var avatar = online.GetRemotePlayer(pair.Key);
                if (avatar == null || !ReferenceEquals(avatar, pair.Value))
                {
                    waitingFor = "Required Keeper Changed During Preparation";
                    return false;
                }
            }
            waitingFor = string.Empty;
            return IsCurrentWorldEntryCycle(cycle) && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) && ReferenceEquals(game.player, player) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
                ReferenceEquals(CosmeticsSync.Instance, cosmetics);
        }

        private void AllPlayersReady()
        {
            object cycle = worldEntryCycle;
            if (!isWaitingForSync || worldEntryFailed || worldEntryFinishStarted ||
                !localPlayerReady || !localWorldEntryPrepared)
                return;
            if (!PollWorldEntryWaits(cycle)) return;
            if (!IsPostLoadWarmupReady(out string waitingFor) || !IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("Player setup changed before world entry.", cycle);
                return;
            }
            worldEntryFinishStarted = true;
            FinishStartingGameplay(cycle);
        }

        internal bool NotifyRequiredPlayerLeftLobby(CSteamID peer)
        {
            if (!isWaitingForSync || worldEntryFailed || !worldEntryRoster.Contains(peer))
                return false;
            FailWorldEntry("A required player disconnected while loading. Please recreate the lobby.", worldEntryCycle);
            return true;
        }

        // Implemented with the released-native failure claim; suites that
        // link this file without it never hold a claim.
        partial void IsReleasedNativeFailureCycleClaimedCore(
            WorldEntryLoadAttempt attempt, object cycle, ref bool claimed);

        private bool IsReleasedNativeFailureCycleClaimed(WorldEntryLoadAttempt attempt,
            object cycle)
        {
            bool claimed = false;
            IsReleasedNativeFailureCycleClaimedCore(attempt, cycle, ref claimed);
            return claimed;
        }

        private void FailWorldEntry(string reason, object cycle = null)
        {
            if (worldEntryFailed || cycle != null && !IsCurrentWorldEntryCycle(cycle))
                return;

            object expectedCycle = cycle ?? worldEntryCycle;
            WorldEntryLoadAttempt expectedAttempt = worldEntryAttempt;
            // A released-native failure owner that already claimed this exact
            // cycle is running its own cleanup; its failure is never offered to
            // another owner, which could reset the cycle under it.
            bool claimedByOwner = IsReleasedNativeFailureCycleClaimed(expectedAttempt,
                expectedCycle);
            if (!claimedByOwner &&
                ReceivedSaveNativeReadCoordinator.TryAbortPendingForWorldEntry(
                    this, expectedCycle, expectedAttempt, reason))
                return;
            if (!claimedByOwner &&
                ReceivedSaveNativeReadCoordinator.TryAbortPostHandoffMapWaitForWorldEntry(
                    this, expectedCycle, expectedAttempt, reason))
                return;

            // The native-read recovery path can invoke owner/UI callbacks. Do
            // not let a refused old cleanup mark a replacement cycle failed.
            if (!ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(worldEntryCycle, expectedCycle) ||
                !ReferenceEquals(worldEntryAttempt, expectedAttempt) ||
                !isWaitingForSync || worldEntryFailed ||
                expectedCycle != null && !IsCurrentWorldEntryCycle(expectedCycle))
                return;

            worldEntryFailed = true;
            pendingWorldEntryFailure = reason;
            RetireFreshHostWorldEntryStageForCycleReset();
            warmupTimer?.Cancel();
            postLoadWarmupInProgress = false;
            CoopMod.Logger.LogError("[GameLoadSync] World entry aborted: " + reason);
            // Before Intro.ShowIntro is intercepted, vanilla still owns queued
            // load callbacks. Keep its completion blocked, then tear down when
            // NotifyReadyForIntro captures that continuation; never allow it to
            // fall through into offline gameplay after leaving the lobby.
            if (localPlayerReady)
            {
                if (!TryHandleReleasedNativeWorldEntryFailureIfOwned(reason,
                        expectedCycle, expectedAttempt))
                    AbortFailedWorldEntry(reason);
            }
            else if (!TryHandlePreHandoffEntrantWorldEntryFailureIfOwned(reason,
                    expectedCycle, expectedAttempt))
            {
                // A host owns the native load and can say it failed. A client
                // with no owner keeps the native-intro wait so an in-flight
                // load can still reach its intercepted intro.
                UpdateStatusText(IsLocalLobbyHost()
                    ? "Load Failed: " + reason
                    : "Load Cancelled; Waiting For Native Loading To Finish", log: false);
            }
        }
    }
}
