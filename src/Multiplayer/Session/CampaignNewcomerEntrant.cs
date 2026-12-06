using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Client side of the never-enrolled route. While this installation waits
    /// in the lobby, the exact session host may prepare it as a newcomer of the
    /// campaign it is about to start. A running joiner may be prepared the same
    /// way for exactly its adopted running-join attempt, while its checkpoint
    /// request still waits for the host's offer.
    /// <list type="bullet">
    /// <item>The prepare is admitted by the receive gate's pre-enrollment path:
    /// session tuple, exact lobby owner, addressed to this player.</item>
    /// <item>The newcomer entrant is created from the frame's exact attempt
    /// tuple.</item>
    /// <item>One fresh body is produced from this installation's own native
    /// fresh recipe and configured appearance, at the start point the
    /// prepare names.</item>
    /// </list>
    /// The produced body, its position and any announced continuation are kept
    /// for the received-entry check, which later requires this player's new
    /// keeper to carry exactly that body. Nothing here installs, selects, or
    /// grants gameplay authority.
    /// </summary>
    internal static class CampaignNewcomerEntrant
    {
        private sealed class Record : CampaignNewcomerEntrantRecords.IProvider
        {
            private readonly SteamP2PManager transport;
            private readonly SteamLobbyManager lobby;
            private readonly ActorOperationSessionBinding session;
            private readonly CampaignNewcomerEntrantRecords.AttemptIdentity identity;
            // A running joiner is prepared after its attempt started, so its
            // record lives only while exactly that attempt does.
            private readonly bool requiresStartedAttempt;
            internal readonly NativeBootstrapEnrollmentAttempt Attempt;
            private byte[] producedBody;
            private float producedX;
            private float producedY;
            private float producedZ;
            private int retired;

            internal Record(SteamP2PManager transport, SteamLobbyManager lobby,
                ActorOperationSessionBinding session, NativeBootstrapEnrollmentAttempt attempt,
                CampaignNewcomerEntrantRecords.AttemptIdentity identity,
                bool requiresStartedAttempt)
            {
                this.transport = transport;
                this.lobby = lobby;
                this.session = session;
                this.identity = identity;
                this.requiresStartedAttempt = requiresStartedAttempt;
                Attempt = attempt;
            }

            internal NativeBootstrapEnrollmentCoordinator.EntrantEnrollment Enrollment;
            public ActorOperationSessionBinding Session => session;
            public CampaignNewcomerEntrantRecords.AttemptIdentity Identity => identity;

            internal bool IsOwnerCurrent()
            {
                try
                {
                    if (Volatile.Read(ref retired) != 0 ||
                        !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                        !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != Attempt.LobbyId ||
                        !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                        return false;
                    // Before GAME_START no attempt exists; afterwards it must be
                    // exactly the attempt this player was enrolled for. A running
                    // joiner's attempt existed before its prepare.
                    WorldEntryLoadAttempt started = transport.ActiveWorldEntryAttempt;
                    return started == null
                        ? !requiresStartedAttempt
                        : identity.Matches(started);
                }
                catch (Exception) { return false; }
            }

            internal bool IsHostRecipientCurrent(ulong host)
            {
                try
                {
                    return host == Attempt.HostSteamId &&
                        ReferenceEquals(SteamP2PManager.Instance, transport) &&
                        SteamP2PManager.IsExactCurrentLobbyOwner(new CSteamID(host));
                }
                catch (Exception) { return false; }
            }

            internal bool Produce(ulong localSteamId, float x, float y, float z,
                out byte[] body, out NativeBootstrapEnrollmentRefusal refusalCode,
                out string refusal)
            {
                body = null;
                refusalCode = NativeBootstrapEnrollmentRefusal.ProducerUnavailable;
                refusal = "this player's fresh keeper could not be produced";
                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                CosmeticsSync cosmetics = CosmeticsSync.Instance;
                if (localSteamId == 0UL || localSteamId != session.LocalActorSteamId ||
                    profiles == null || cosmetics == null || !IsOwnerCurrent())
                    return false;
                NativeFreshPersonalStateSource source = null;
                try
                {
                    if (!NativeFreshPersonalStateProducer.TryCreate(out source,
                            out string sourceError) || source == null ||
                        !source.TryCaptureRecipe(out NativeFreshPersonalRecipe recipe) ||
                        recipe == null || !IsOwnerCurrent())
                    {
                        if (!string.IsNullOrEmpty(sourceError)) refusal = sourceError;
                        return false;
                    }
                    Func<bool> live = IsOwnerCurrent;
                    if (!cosmetics.TryCaptureNativeBootstrapDefaultAppearance(localSteamId,
                            live, out CosmeticsSync.NativeBootstrapAppearanceCapture appearance,
                            out string appearanceError) || appearance == null ||
                        !appearance.IsCurrent(live))
                    {
                        if (!string.IsNullOrEmpty(appearanceError)) refusal = appearanceError;
                        return false;
                    }
                    if (!profiles.TryProduceNativeBootstrapEntrantProfileBody(recipe,
                            localSteamId, x, y, z, appearance.State, live,
                            out NativeBootstrapProfileBodyContent content,
                            out string produceRefusal) ||
                        content == null || content.OwnerSteamId != localSteamId ||
                        !IsOwnerCurrent())
                    {
                        if (!string.IsNullOrEmpty(produceRefusal)) refusal = produceRefusal;
                        return false;
                    }
                    body = content.GetProfileBody();
                    producedBody = (byte[])body.Clone();
                    producedX = x;
                    producedY = y;
                    producedZ = z;
                    refusal = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    body = null;
                    refusal = "fresh keeper production failed safely: " +
                        exception.GetType().Name;
                    return false;
                }
                finally
                {
                    try { source?.Dispose(); }
                    catch (Exception) { }
                }
            }

            public CampaignNewcomerEntrantRecords.ProducedNewcomer Snapshot()
            {
                NativeBootstrapEnrollmentCoordinator.EntrantEnrollment entrant = Enrollment;
                byte[] produced = producedBody;
                if (entrant == null || produced == null || Volatile.Read(ref retired) != 0)
                    return null;
                return new CampaignNewcomerEntrantRecords.ProducedNewcomer(
                    entrant.LocalSteamId, entrant.BootstrapId, entrant.BaseReference,
                    producedX, producedY, producedZ, produced,
                    entrant.State == NativeBootstrapEnrollmentCoordinator.EntrantState.Published
                        ? entrant.PublishedReference : null);
            }

            public void Retire()
            {
                Interlocked.Exchange(ref retired, 1);
                NativeBootstrapEnrollmentCoordinator.EntrantEnrollment entrant = Enrollment;
                if (entrant != null) NativeBootstrapEnrollmentCoordinator.RetireEntrant(entrant);
            }
        }

        /// <summary>
        /// Client receive hook for opcode 127, before the receive gate. When no
        /// enrollment exists yet and a NewcomerPrepare for this player arrives
        /// from the exact session host, creates the newcomer entrant from the
        /// frame's exact attempt and routes the frame to it. That is either
        /// before GAME_START, or for a running joiner whose prepare names
        /// exactly its adopted attempt while its checkpoint request still
        /// waits for the host's offer. Returns true only when it routed the
        /// frame itself.
        /// </summary>
        internal static bool TryAcceptPrepare(SteamP2PManager transport, SteamLobbyManager lobby,
            ActorOperationSessionBinding session, ulong sender, byte[] data, int length,
            NativeBootstrapEnrollmentReceiveContext context)
        {
            try
            {
                if (transport == null || lobby == null || session == null ||
                    session.Role != ActorOperationSessionRole.Client ||
                    MainGame.game_started ||
                    NativeBootstrapEnrollmentCoordinator.ActiveEntrant != null)
                    return false;
                WorldEntryLoadAttempt started = transport.ActiveWorldEntryAttempt;
                if (started != null &&
                    (!transport.IsActiveClientRunningGameJoinAttempt(started) ||
                     !SaveTransferManager.IsAwaitingCheckpointOfferFor(started)))
                    return false;
                if (NativeBootstrapEnrollmentReceiveGate.TryAdmitNewcomerPrepareWithoutEntrant(
                        sender, data, length, context,
                        out NativeBootstrapEnrollmentCodec.Frame frame) !=
                    NativeBootstrapEnrollmentReceiveResult.Routed || frame == null ||
                    !NativeBootstrapEnrollmentAttempt.TryCreate(frame.LobbyId,
                        frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                        frame.LoadId, frame.CopyRoster(),
                        out NativeBootstrapEnrollmentAttempt attempt) ||
                    !attempt.Contains(session.LocalActorSteamId) ||
                    !CampaignNewcomerEntrantRecords.AttemptIdentity.TryCreate(frame.LobbyId,
                        frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                        frame.LoadId, frame.CopyRoster(),
                        out CampaignNewcomerEntrantRecords.AttemptIdentity identity) ||
                    (started != null && (!identity.Matches(started) ||
                        !ReferenceEquals(transport.ActiveWorldEntryAttempt, started))))
                    return false;

                var record = new Record(transport, lobby, session, attempt, identity,
                    requiresStartedAttempt: started != null);
                INativeBootstrapEnrollmentTransport enrollmentTransport =
                    transport.CreateNativeBootstrapEnrollmentTransport(session);
                if (enrollmentTransport == null) return false;
                var request = new NativeBootstrapEnrollmentCoordinator.EntrantRequest
                {
                    Purpose = NativeBootstrapEnrollmentPurpose.Newcomer,
                    Attempt = attempt,
                    LocalSteamId = session.LocalActorSteamId,
                    IsOwnerCurrent = record.IsOwnerCurrent,
                    IsHostRecipientCurrent = record.IsHostRecipientCurrent,
                    Transport = enrollmentTransport,
                    Produce = record.Produce,
                    // This prepare arrives before the incoming save supplies its
                    // world seed and profile prefix. Do not read the previous
                    // native save's seed to manufacture a claim; the host's
                    // committed roster and retained-record checks still decide
                    // whether a no-claim fresh enrollment is safe.
                    ReturningClaim = null,
                    OnReturningDecisionVerified =
                        NativeBootstrapEnrollmentCoordinator.ContinueAfterVerifiedReturningDecision,
                    OnPublished = published => Log("the host saved this player's new keeper"),
                    OnFailure = (failed, reason) => OnEntrantEnrollmentFailed(failed, reason,
                        hostStartPrepare: started == null, session: session,
                        lobbyId: attempt.LobbyId)
                };
                double now = Time.realtimeSinceStartup;
                if (!NativeBootstrapEnrollmentCoordinator.TryBeginEntrant(request, now,
                        out NativeBootstrapEnrollmentCoordinator.EntrantEnrollment entrant,
                        out _) || entrant == null)
                    return false;
                record.Enrollment = entrant;
                CampaignNewcomerEntrantRecords.Install(record);
                NativeBootstrapEnrollmentCoordinator.HandleFrame(sender, frame, false, now);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static void RetireForSession(ActorOperationSessionBinding session) =>
            CampaignNewcomerEntrantRecords.RetireForSession(session);

        // Decision 31: a host-start newcomer that the host refused with AttemptRetired
        // leaves the lobby, because the start goes on without it. The leave is only
        // recorded here and performed by PumpRefusedHostStartLeave, never inside the
        // receive callback that ended the enrollment.
        private static readonly object RefusedLeaveGate = new object();
        private static ulong pendingRefusedLeaveLobby;
        private static ActorOperationSessionBinding pendingRefusedLeaveSession;

        internal static void OnEntrantEnrollmentFailed(
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment failed, string reason,
            bool hostStartPrepare, ActorOperationSessionBinding session, ulong lobbyId)
        {
            Log("new keeper enrollment ended: " + reason);
            if (failed == null ||
                !RefusesHostStartEnrollment(hostStartPrepare, failed.HostRefusal) || lobbyId == 0UL)
                return;
            ScheduleRefusedHostStartLeave(lobbyId, session);
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] The host is starting the game without you, so you are leaving " +
                    "this lobby. Rejoin the lobby to join the running game.");
            }
            catch (Exception) { }
        }

        /// <summary>
        /// True only for a host-start prepare that the host refused with AttemptRetired.
        /// A running-join newcomer and every other refusal keep today's behaviour.
        /// </summary>
        internal static bool RefusesHostStartEnrollment(bool hostStartPrepare,
            NativeBootstrapEnrollmentRefusal? hostRefusal) =>
            hostStartPrepare && hostRefusal == NativeBootstrapEnrollmentRefusal.AttemptRetired;

        internal static void ScheduleRefusedHostStartLeave(ulong lobbyId,
            ActorOperationSessionBinding session)
        {
            lock (RefusedLeaveGate)
            {
                pendingRefusedLeaveLobby = lobbyId;
                pendingRefusedLeaveSession = session;
            }
        }

        /// <summary>
        /// Performs a pending leave recorded by a refused host-start newcomer. A lobby
        /// that is already gone, closing, or no longer this player's session is left alone.
        /// </summary>
        internal static void PumpRefusedHostStartLeave(SteamP2PManager transport)
        {
            ulong lobbyId;
            ActorOperationSessionBinding session;
            lock (RefusedLeaveGate)
            {
                lobbyId = pendingRefusedLeaveLobby;
                session = pendingRefusedLeaveSession;
                pendingRefusedLeaveLobby = 0UL;
                pendingRefusedLeaveSession = null;
            }
            if (lobbyId == 0UL) return;
            try
            {
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                if (transport == null || lobby == null || !lobby.IsInLobby ||
                    lobby.CurrentLobbyID.m_SteamID != lobbyId || MainGame.game_started ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                    return;
                Log("leaving the lobby after the host refused this player's new keeper");
                lobby.LeaveLobby("newcomer_start_continued_without_you");
            }
            catch (Exception exception)
            {
                Log("could not leave the lobby after the refusal: " + exception.GetType().Name);
            }
        }

        private static void Log(string message)
        {
            try { CoopMod.Logger.LogInfo("[Newcomer] " + message); }
            catch (Exception) { }
        }
    }
}
