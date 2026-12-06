using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The presentation command lane, opcode 129, in shadow mode. The initiator
    /// of a cutscene sends the commands of a first set of kinds beside the
    /// cutscene messages observers act on today; a receiver validates each
    /// frame and keeps a checkpoint per authenticated sender. Nothing is
    /// applied on either side unless a cutscene's catalog switch is on, and no
    /// shipped row is, so what a player sees does not change; a row that is on
    /// has its letterbox and fade written by the receiver's native applier. The
    /// decisions live in the Steam-free <see cref="PresentationShadowReceiver"/>
    /// and <see cref="PresentationShadowEmitter"/>; this partial moves bytes,
    /// keeps them to the session and the world they were made in, and logs.
    /// </summary>
    public partial class SteamP2PManager
    {
        // The presentations other players send, one checkpoint per sender.
        // Forgotten with a released peer and cleared at both session boundaries.
        // Its native applier writes the letterbox and the fade of a cutscene whose
        // catalog switch is on, and no shipped row is, so it is asked about nothing.
        private readonly PresentationShadowReceiver presentationShadow =
            new PresentationShadowReceiver(null, PresentationNativeScreenSink.CreateApplier());

        // The presentation this player sends as the initiator of a cutscene,
        // bound to the exact application session and world generation it opened in.
        private readonly PresentationShadowTransportLifetime presentationShadowLifetime =
            new PresentationShadowTransportLifetime();

        private readonly PresentationShadowSummary[] presentationShadowReleased =
            new PresentationShadowSummary[PresentationShadowReceiver.MaximumOwners];

        // When an opening over the emitter's cap was last reported, so the
        // report stays one line a minute.
        private float presentationShadowCapReportedAt = float.NegativeInfinity;

        /// <summary>
        /// One presentation command frame from a lobby member, after the receive
        /// funnel admitted it. The explicit envelope carries the sender nonce;
        /// this handler repeats membership and compatibility checks, proves that
        /// nonce against the bound and advertised transport state, captures its
        /// exact peer lifetime, then passively rechecks the captured session,
        /// world and transport before the receiver can mutate. The receiver
        /// checkpoints under the authenticated sender only, never an id it
        /// carries, and applies nothing. A command that names a session member
        /// is taken only when that member is the sender, this player or an
        /// admitted peer, read for the frame beside the other native reads and
        /// handed to the receiver; any other member is refused before the
        /// checkpoint sees the command.
        /// </summary>
        private void HandlePresentationCommandMessage(
            CSteamID senderID, byte[] data, int length, WorldGenerationEnvelope envelope)
        {
            float now = Time.realtimeSinceStartup;
            ActorOperationSessionBinding session = worldEntrySession;
            ActorOperationSessionBinding actorSession = null;
            bool actorSessionCaptured = session != null &&
                ActorOperationSession.TryGetLocalBinding(
                    session.LobbyId, session.LocalActorSteamId, out actorSession);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            bool steamInitialized = SteamManager.Initialized;
            WorldEntryLoadAttempt acceptedWorldAttempt = activeWorldEntryAttempt;
            ActorOperationSessionBinding worldSession = activeWorldGenerationSession;
            WorldEntryLoadAttempt worldAttempt = activeWorldGenerationAttempt;
            IWorldGenerationNativeRootProof worldRoots = activeWorldGenerationRoots;
            ulong generation = ActiveWorldGenerationId;
            ReliableTransport transport = Reliable;
            if (session == null || !actorSessionCaptured || !ReferenceEquals(actorSession, session) ||
                !steamInitialized || !ReferenceEquals(acceptedWorldAttempt, worldAttempt) ||
                generation == 0UL || envelope == null ||
                envelope.SenderNonce == 0UL || !envelope.MatchesSession(session) ||
                envelope.WorldGenerationId != generation || data == null || length < 1 ||
                length > data.Length || !IsCurrentLobbyMember(senderID) ||
                lobby?.IsPeerCompatibilityValidated(senderID) != true)
            {
                LogPresentationShadowRefusal(senderID, "it is not from a validated member of the active world", now);
                return;
            }

            // The receive funnel accepts a bound nonce or a newly advertised
            // nonce for its early wrapper gate. A replay mark may change only
            // after the stricter bound-plus-advertised proof succeeds here.
            object nonceLifetime = transport != null &&
                transport.IsCurrentRemoteNonce(senderID, envelope.SenderNonce)
                    ? transport.CaptureRemoteNonceLifetime(senderID, envelope.SenderNonce)
                    : null;

            // This root proof can call native code. Keep it before the final
            // callback-free identity checks, which catch any replacement it
            // caused together with membership, compatibility or nonce reads.
            bool rootsCurrent = worldRoots != null && worldRoots.IsCurrent();

            // The members a command may name are read here, beside the other
            // callback-capable reads, so the final fence below also catches any
            // replacement that reading them caused.
            ulong[] sessionMembers = rootsCurrent
                ? CapturePresentationSessionMembers(session)
                : null;
            if (!rootsCurrent || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                peerReleases.IsReleased(senderID.m_SteamID) ||
                !IsPresentationCommandContextCurrent(
                    session, actorSession, lobby, steamInitialized,
                    acceptedWorldAttempt, worldSession, worldAttempt, worldRoots,
                    generation, transport, senderID, envelope.SenderNonce, nonceLifetime))
            {
                LogPresentationShadowRefusal(senderID, "its sender incarnation or active world changed", now);
                return;
            }

            EnsurePresentationShadowRecords();

            // The opcode is the first byte; the frame is the rest.
            PresentationShadowOutcome outcome = presentationShadow.Accept(
                senderID.m_SteamID,
                envelope.SenderNonce,
                session.Epoch,
                generation,
                data,
                1,
                length - 1,
                now,
                sessionMembers,
                out PresentationCommand command,
                out PresentationShadowSummary released);
            if (!released.IsEmpty)
                LogPresentationShadowReceived(released, "");

            switch (outcome)
            {
                case PresentationShadowOutcome.Opened:
                case PresentationShadowOutcome.Applied:
                case PresentationShadowOutcome.Closed:
                    return;
                default:
                    LogPresentationShadowRefusal(
                        senderID,
                        DescribePresentationShadowOutcome(
                            outcome, command, senderID.m_SteamID, sessionMembers),
                        now);
                    return;
            }
        }

        /// <summary>
        /// The members of the session a command may name, as this machine
        /// sees them now: this player's own actor of the session, and the
        /// admitted peers, the lobby members that finished compatibility
        /// validation and have not been released, who are also the peers a
        /// broadcast reaches. The sender is a member by being authenticated,
        /// and the receiver counts it. No roster is kept: the list is read for
        /// each frame, handed to the receiver and dropped, so a member who is
        /// released or never admitted is not on the next one.
        /// </summary>
        private ulong[] CapturePresentationSessionMembers(ActorOperationSessionBinding session)
        {
            CSteamID[] admitted = GetCurrentAdmittedRemotePeers();
            var members = new ulong[admitted.Length + 1];
            members[0] = session.LocalActorSteamId;
            for (int i = 0; i < admitted.Length; i++)
                members[i + 1] = admitted[i].m_SteamID;
            return members;
        }

        private bool IsPresentationCommandContextCurrent(
            ActorOperationSessionBinding session,
            ActorOperationSessionBinding actorSession,
            SteamLobbyManager lobby,
            bool steamInitialized,
            WorldEntryLoadAttempt acceptedWorldAttempt,
            ActorOperationSessionBinding worldSession,
            WorldEntryLoadAttempt worldAttempt,
            IWorldGenerationNativeRootProof worldRoots,
            ulong generation,
            ReliableTransport transport,
            CSteamID senderID,
            ulong senderNonce,
            object nonceLifetime)
        {
            ActorOperationSessionBinding currentActorSession = null;
            bool actorSessionCurrent = actorSession != null &&
                ActorOperationSession.TryGetLocalBinding(
                    actorSession.LobbyId, actorSession.LocalActorSteamId,
                    out currentActorSession) &&
                ReferenceEquals(currentActorSession, actorSession);
            return session != null && actorSessionCurrent && ReferenceEquals(actorSession, session) &&
                lobby != null && steamInitialized && SteamManager.Initialized &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                acceptedWorldAttempt != null && ReferenceEquals(activeWorldEntryAttempt, acceptedWorldAttempt) &&
                ReferenceEquals(acceptedWorldAttempt, worldAttempt) &&
                worldSession != null && worldAttempt != null && worldRoots != null &&
                transport != null && nonceLifetime != null &&
                ReferenceEquals(Instance, this) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldGenerationSession, worldSession) &&
                ReferenceEquals(worldSession, session) &&
                ReferenceEquals(activeWorldGenerationAttempt, worldAttempt) &&
                activeWorldGenerationId == generation && generation != 0UL &&
                ReferenceEquals(activeWorldGenerationRoots, worldRoots) &&
                ReferenceEquals(Reliable, transport) &&
                transport.IsRemoteNonceLifetimeCurrent(senderID, senderNonce, nonceLifetime);
        }

        // The receiver as a peer-release store. Registered on the first frame it
        // is asked to judge, because nothing is cleaned up before a presentation
        // exists, and registration is idempotent.
        private PresentationShadowPeerRecords presentationShadowRecords;

        private void EnsurePresentationShadowRecords()
        {
            if (presentationShadowRecords != null)
                return;

            presentationShadowRecords = new PresentationShadowPeerRecords(
                presentationShadow,
                () => Time.realtimeSinceStartup,
                summary => LogPresentationShadowReceived(summary, ""));
            if (!PeerSessionReleaseHub.Shared.Register(presentationShadowRecords))
            {
                CoopMod.Logger.LogWarning(
                    "[PresentationShadow] Receiver was not registered for peer release");
            }
        }

        /// <summary>The shared release of a peer: its presentation and its place.</summary>
        private void ForgetPresentationShadowPeer(CSteamID peer)
        {
            if (presentationShadow.Forget(peer.m_SteamID, Time.realtimeSinceStartup,
                    out PresentationShadowSummary released) && !released.IsEmpty)
            {
                LogPresentationShadowReceived(released, "");
            }
        }

        /// <summary>
        /// A session boundary: every received presentation is let go with its
        /// summary, and the one this player sends is dropped without an end,
        /// as its receivers drop theirs.
        /// </summary>
        private void ClearPresentationShadow(string when)
        {
            int released = presentationShadow.Clear(Time.realtimeSinceStartup, presentationShadowReleased);
            for (int i = 0; i < released; i++)
            {
                LogPresentationShadowReceived(presentationShadowReleased[i], " (" + when + ")");
                presentationShadowReleased[i] = default(PresentationShadowSummary);
            }

            if (presentationShadowLifetime.Reset(out PresentationShadowEmission sent))
                LogPresentationShadowSent(sent, " (" + when + ")");
            presentationShadowCapReportedAt = float.NegativeInfinity;
        }

        /// <summary>
        /// Opens this player's shadow presentation of a cutscene it initiates,
        /// ending one that is still open. The id of the open presentation, or
        /// zero when none could be opened: no live session or active world, an
        /// opening over the cap, or a script name a command cannot carry.
        /// </summary>
        internal uint BeginPresentationShadow(string scriptName, Vector3 origin)
        {
            if (presentationShadowLifetime.IsOpen)
                EndPresentationShadow(presentationShadowLifetime.PresentationId, PresentationEndCause.Superseded);

            float now = Time.realtimeSinceStartup;
            PresentationShadowTransportResult opened = presentationShadowLifetime.TryBegin(
                scriptName,
                origin.x,
                origin.y,
                origin.z,
                now,
                CapturePresentationShadowContext,
                PresentationShadowRecipients,
                SendPresentationShadowFrameCore);
            if (!opened.Summary.IsEmpty)
                LogPresentationShadowSent(opened.Summary, opened.Dropped
                    ? " (its session or world changed, so no end is sent)"
                    : "; its opening was not sent");

            if (opened.Emit == PresentationShadowEmit.OverCap &&
                !(now - presentationShadowCapReportedAt < PresentationShadowEmitter.OpeningWindowSeconds))
            {
                presentationShadowCapReportedAt = now;
                CoopMod.Logger.LogWarning(
                    "[PresentationShadow] Did not open a presentation for '" +
                    PresentationShadowText.Printable(scriptName) +
                    "': over the cap of " + PresentationShadowEmitter.MaximumOpeningsPerMinute + " a minute");
            }

            return opened.Emit == PresentationShadowEmit.Frame && !opened.Dropped
                ? opened.PresentationId
                : 0U;
        }

        internal void EmitPresentationShadowLetterbox(uint presentationId, bool on, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryLetterbox(on, seconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowFade(
            uint presentationId, bool nativeFadeIn, float? seconds, byte red, byte green, byte blue, byte alpha)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryFade(nativeFadeIn, seconds, red, green, blue, alpha, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCameraFlyTo(
            uint presentationId, long targetUniqueId, string targetObjId, string targetCustomTag,
            string targetName, Vector3 position, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCameraFlyTo(targetUniqueId, targetObjId, targetCustomTag, targetName,
                        position.x, position.y, position.z, seconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCameraFlyBack(uint presentationId, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCameraFlyBack(seconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCameraCinematicFly(
            uint presentationId, long targetUniqueId, string targetObjId, string targetCustomTag,
            ulong targetMemberId, string targetName, Vector3 position, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCameraCinematicFly(targetUniqueId, targetObjId, targetCustomTag,
                        targetMemberId, targetName, position.x, position.y, position.z, seconds,
                        now, recipients, out frame));
        }

        internal void EmitPresentationShadowCameraCinematics(
            uint presentationId, long targetUniqueId, string targetObjId, string targetCustomTag,
            ulong targetMemberId, float holdSeconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCameraCinematics(targetUniqueId, targetObjId, targetCustomTag,
                        targetMemberId, holdSeconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCameraShake(uint presentationId, string presetName)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCameraShake(presetName, now, recipients, out frame));
        }

        internal void EmitPresentationShadowBubble(uint presentationId, PresentationBubbleColor color, Vector3 position, string text)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryEffectBubble(color, position.x, position.y, position.z, text, now, recipients, out frame));
        }

        /// <summary>
        /// Open the intro skip attempt's cleanup ledger on this machine, when a grant is taken. It is local
        /// to the receiver and sends nothing.
        /// </summary>
        internal bool OpenIntroSkipCleanup()
        {
            return presentationShadow.OpenSkipCleanup();
        }

        /// <summary>
        /// Discharge the intro skip attempt's cleanup once, for the cause that ends its grant. Returns the
        /// number of restores discharged; zero when no grant's ledger is open.
        /// </summary>
        internal int DischargeIntroSkipCleanup(PresentationEndCause cause)
        {
            return presentationShadow.DischargeSkipCleanup(cause);
        }

        internal void EmitPresentationShadowAudioCue(uint presentationId, string soundName, bool looping)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryAudioCue(soundName, looping, now, recipients, out frame));
        }

        internal void EmitPresentationShadowAudioStop(uint presentationId, string soundName, float fadeSeconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryAudioStop(soundName, fadeSeconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowAudioGroupVolume(
            uint presentationId, string groupName, float volume, float fadeSeconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryAudioGroupVolume(groupName, volume, fadeSeconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowPlaylistPause(uint presentationId, string playlistName, bool paused)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryPlaylistPause(playlistName, paused, now, recipients, out frame));
        }

        internal void EmitPresentationShadowMusicOverride(uint presentationId, string trackName, bool on)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryMusicOverride(trackName, on, now, recipients, out frame));
        }

        internal void EmitPresentationShadowAmbientPlay(uint presentationId, string clipName)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryAmbientPlay(clipName, now, recipients, out frame));
        }

        internal void EmitPresentationShadowAudioSnapshot(uint presentationId, string snapshotName, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryAudioSnapshot(snapshotName, seconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowFilter(uint presentationId, PresentationFilterKind filter, bool on)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryFilter(filter, on, now, recipients, out frame));
        }

        internal void EmitPresentationShadowHudObject(uint presentationId, bool active)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryHudObject(active, now, recipients, out frame));
        }

        internal void EmitPresentationShadowHudAlpha(uint presentationId, bool shown)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryHudAlpha(shown, now, recipients, out frame));
        }

        internal void EmitPresentationShadowSubtitle(uint presentationId, string key)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TrySubtitle(key, now, recipients, out frame));
        }

        internal void EmitPresentationShadowIllustration(
            uint presentationId, bool visible, string illustrationName, float seconds)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryIllustrationShow(visible, illustrationName, seconds, now, recipients, out frame));
        }

        internal void EmitPresentationShadowIllustrationPanel(
            uint presentationId, PresentationPanelState state)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryIllustrationPanel(state, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCornerTalk(
            uint presentationId, PresentationVoice voice, string speakerSprite, string text)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCornerTalk(voice, speakerSprite, text, now, recipients, out frame));
        }

        internal void EmitPresentationShadowCornerTalkHide(uint presentationId)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryCornerTalkHide(now, recipients, out frame));
        }

        internal void EmitPresentationShadowPerspectiveText(uint presentationId)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryPerspectiveText(now, recipients, out frame));
        }

        internal void EmitPresentationShadowPerspectiveTextEnd(uint presentationId)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryPerspectiveTextEnd(now, recipients, out frame));
        }

        internal void EmitPresentationShadowTutorial(uint presentationId, ushort tutorialCode)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryTutorial(tutorialCode, now, recipients, out frame));
        }

        internal void EmitPresentationShadowTutorialHide(uint presentationId)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryTutorialHide(now, recipients, out frame));
        }

        internal void EmitPresentationShadowIntroPlay(uint presentationId, PresentationIntroMode mode)
        {
            EmitPresentationShadowCommand(presentationId,
                (PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame) =>
                    emitter.TryIntroPlay(mode, now, recipients, out frame));
        }

        /// <summary>
        /// Ends this player's open shadow presentation, when it is the one named,
        /// with its cause, and logs its account once. A presentation whose world
        /// changed is dropped without an end: a frame made now would travel
        /// under the new world generation, where every receiver first lets the
        /// presentation go as its world changed and then refuses the end as
        /// unknown. Each receiver lets it go with the sender's next frame there,
        /// or when the sender is released or the session ends.
        /// </summary>
        internal void EndPresentationShadow(uint presentationId, PresentationEndCause cause)
        {
            if (presentationId == 0U || presentationShadowLifetime.PresentationId != presentationId)
                return;

            PresentationShadowTransportResult ended = presentationShadowLifetime.End(
                presentationId,
                cause,
                Time.realtimeSinceStartup,
                CapturePresentationShadowContext,
                PresentationShadowRecipients,
                SendPresentationShadowFrameCore);
            if (!ended.Summary.IsEmpty)
            {
                string suffix = ended.Dropped
                    ? " (its session or world changed, so no end is sent)"
                    : ended.Sent
                        ? string.Empty
                        : "; its end was not sent";
                LogPresentationShadowSent(ended.Summary, suffix);
            }
        }

        internal bool IsPresentationShadowOpen(uint presentationId)
        {
            bool open = presentationShadowLifetime.IsOpenCurrent(
                presentationId,
                CapturePresentationShadowContext,
                out PresentationShadowTransportResult result);
            if (!result.Summary.IsEmpty)
                LogPresentationShadowSent(result.Summary, " (its session or world changed, so no end is sent)");
            return open;
        }

        internal bool IsPresentationShadowSessionCurrent(uint presentationId)
        {
            return presentationShadowLifetime.IsSessionCurrent(
                presentationId,
                CapturePresentationShadowContext());
        }

        /// <summary>
        /// The member id of this player's own avatar in the named presentation:
        /// the local actor of the session it opened in, the authenticated Steam
        /// id that session knows this player by. Zero when that presentation is
        /// not open in the current session.
        /// </summary>
        internal ulong PresentationShadowLocalMemberId(uint presentationId)
        {
            PresentationShadowTransportContext current = CapturePresentationShadowContext();
            return presentationShadowLifetime.IsSessionCurrent(presentationId, current)
                ? current.LocalActorSteamId
                : 0UL;
        }

        private PresentationShadowTransportContext CapturePresentationShadowContext()
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (session == null ||
                !TryGetActiveWorldGenerationNamespace(out object worldNamespace, out ulong generation) ||
                !ReferenceEquals(worldNamespace, session))
            {
                return default(PresentationShadowTransportContext);
            }

            return new PresentationShadowTransportContext(
                session,
                session.Epoch,
                worldNamespace,
                generation,
                session.LocalActorSteamId);
        }

        /// <summary>
        /// The members a frame would go to now: the admitted, validated peers
        /// the broadcast reaches. Each costs the frame one reliable send, which
        /// the emitter charges to the lane's budget.
        /// </summary>
        private int PresentationShadowRecipients()
        {
            return GetCurrentAdmittedRemotePeers().Length;
        }

        private void EmitPresentationShadowCommand(
            uint presentationId,
            PresentationShadowCommandFactory makeCommand)
        {
            PresentationShadowTransportResult emitted = presentationShadowLifetime.Emit(
                presentationId,
                Time.realtimeSinceStartup,
                CapturePresentationShadowContext,
                PresentationShadowRecipients,
                SendPresentationShadowFrameCore,
                makeCommand);
            if (!emitted.Summary.IsEmpty)
                LogPresentationShadowSent(emitted.Summary, " (its session or world changed, so no end is sent)");
        }

        /// <summary>
        /// Broadcasts one frame, reliable, to the validated members. The world
        /// envelope binds it to the session and the active world generation, so
        /// a member in another world refuses it, and the send is refused once
        /// the session it was made in has ended.
        /// </summary>
        private bool SendPresentationShadowFrameCore(byte[] frame, Func<bool> isStillCurrent)
        {
            if (frame == null || frame.Length == 0 || isStillCurrent == null)
                return false;

            byte[] payload;
            using (var writer = new MsgWriter(Op.PresentationCommand, frame.Length + 1))
            {
                writer.WriteRaw(frame);
                payload = writer.ToArray();
            }

            return BroadcastBinary(payload, EP2PSend.k_EP2PSendReliable,
                isStillCurrent);
        }

        private void LogPresentationShadowRefusal(CSteamID senderID, string reason, float now)
        {
            if (receiveFaults.ShouldLog((byte)Op.PresentationCommand, senderID.m_SteamID, now))
            {
                CoopMod.Logger.LogWarning(
                    "[PresentationShadow] Dropped a presentation command from " + senderID + ": " + reason);
            }
        }

        // The two summary lines. Describe escapes the script name, the only
        // string a peer chose; the rest are numbers and fixed words.
        private static void LogPresentationShadowReceived(PresentationShadowSummary summary, string suffix)
        {
            CoopMod.Logger.LogInfo(
                "[PresentationShadow] Received from " + summary.OwnerSteamId + " " +
                summary.Describe() + suffix);
        }

        private static void LogPresentationShadowSent(PresentationShadowEmission summary, string suffix)
        {
            CoopMod.Logger.LogInfo("[PresentationShadow] Sent " + summary.Describe() + suffix);
        }

        private static string DescribePresentationShadowOutcome(
            PresentationShadowOutcome outcome,
            PresentationCommand command,
            ulong senderSteamId,
            ulong[] sessionMembers)
        {
            string frame = command == null
                ? string.Empty
                : " (" + command.Kind + " of presentation " + command.Header.PresentationId +
                  ", sequence " + command.Header.Sequence + ")";
            switch (outcome)
            {
                case PresentationShadowOutcome.Malformed:
                    return "the frame is malformed";
                case PresentationShadowOutcome.WrongEpoch:
                    return "it names another session epoch" + frame;
                case PresentationShadowOutcome.NoRoom:
                    return "no place is free for another sender" + frame;
                case PresentationShadowOutcome.FrameLimited:
                    return "over " + PresentationShadowReceiver.MaximumFramesPerSecond + " frames a second" + frame;
                case PresentationShadowOutcome.OpeningLimited:
                    return "over " + PresentationShadowReceiver.MaximumOpeningsPerMinute + " openings a minute" + frame;
                case PresentationShadowOutcome.Duplicate:
                    return "it was taken already" + frame;
                case PresentationShadowOutcome.Behind:
                    return "a later command was taken already" + frame;
                case PresentationShadowOutcome.Gap:
                    return "a command before it never arrived" + frame;
                case PresentationShadowOutcome.Unknown:
                    return "no presentation of the sender is open here" + frame;
                case PresentationShadowOutcome.NotMember:
                    // The member is a number, so the line stays bounded.
                    return PresentationShadowReceiver.TryFindOutsideMember(
                        command, senderSteamId, sessionMembers, out ulong outside)
                        ? "it names member " + outside + ", who is not in this session" + frame
                        : "it names a member who is not in this session" + frame;
                default:
                    return "the checkpoint refused it" + frame;
            }
        }
    }
}
