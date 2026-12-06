using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which peer owns the character a kill command resolved to. Each peer owns
    /// its own player, so only the owning client can run a real death on it.
    /// </summary>
    public enum KillTargetOwner
    {
        /// <summary>No target, an ambiguous target, or a rejected name.</summary>
        None = 0,

        /// <summary>The command issuer's own character.</summary>
        LocalPlayer,

        /// <summary>A remote player, reachable only through its owning client.</summary>
        RemotePlayer
    }

    /// <summary>What the issuer must do to reach the resolved target.</summary>
    public enum KillIssuerRoute
    {
        /// <summary>Nothing to do: the target is missing, ambiguous or rejected.</summary>
        None = 0,

        /// <summary>The issuer's own character dies immediately, locally.</summary>
        ApplyLocally,

        /// <summary>The issuer is the host and sends the kill to the target's client.</summary>
        SendGrantToTarget,

        /// <summary>The issuer asks the current host to authorize the kill.</summary>
        SendRequestToHost
    }

    /// <summary>Why a local kill could not be applied.</summary>
    public enum KillRefusal
    {
        None = 0,

        /// <summary>The local Steam-ID character cannot be resolved right now.</summary>
        NoLocalCharacter,

        /// <summary>The game is not in an active, started world.</summary>
        GameNotReady,

        /// <summary>The local player is already dead or respawning.</summary>
        AlreadyDead,

        /// <summary>A scene/load transition currently owns the local player.</summary>
        SequenceInProgress,

        /// <summary>A local death sequence is already running.</summary>
        DeathInProgress,

        /// <summary>A remote state application is in progress; a kill would fight it.</summary>
        RemoteApplyActive,

        /// <summary>The native zero-HP call ran but produced no death.</summary>
        NotApplied,

        /// <summary>Another lobby member owns the target, but the request/flow failed.</summary>
        PlayerUnavailable
    }

    /// <summary>
    /// Decision rules for the <c>/kill</c> command and its lane. Every rule here is
    /// pure, so the command's routing, bounds and refusal text can be pinned by a
    /// package-free suite; the wiring supplies only the resolved names and the
    /// membership facts it read from Steam and the lobby.
    ///
    /// The important property is that a kill is never applied to a character the
    /// local peer does not own: the issuer's own character dies locally, and a
    /// remote target is always reached through the current host, which authorizes
    /// the request before the owning client applies the death.
    /// </summary>
    public static class KillCommandPolicy
    {
        /// <summary>Bound for a name typed into the command (Steam personas are 32).</summary>
        public const int MaxKillNameCharacters = 64;

        /// <summary>Bound for the acceptance/rejection notice sent to the requester.</summary>
        public const int MaxKillResultCharacters = 512;

        /// <summary>Inclusive bound for a result frame (version, intent, stage and a bounded notice).</summary>
        public const int MaxKillResultPacketBytes = 768;

        /// <summary>Inclusive bound for an outcome frame (version, intent, stage, requester and a bounded notice).</summary>
        public const int MaxKillOutcomePacketBytes = 768;

        /// <summary>
        /// Version byte of the kill-lane frames. The request, grant, result and
        /// outcome layouts all carry the session epoch and the intent ID, so a
        /// frame of any other version or length is refused before a field is read.
        /// </summary>
        public const byte IntentFrameVersion = 1;

        /// <summary>Exact request frame, opcode included: version, epoch, intent and target.</summary>
        public const int MaxKillRequestPacketBytes = 1 + 8 + 8 + 8 + 1;

        /// <summary>Exact grant frame, opcode included: version, epoch, requester and intent.</summary>
        public const int MaxKillGrantPacketBytes = 1 + 8 + 8 + 8 + 1;

        /// <summary>Exact payload bytes of a request, after the opcode.</summary>
        public const int KillRequestPayloadBytes = MaxKillRequestPacketBytes - 1;

        /// <summary>Exact payload bytes of a grant, after the opcode.</summary>
        public const int KillGrantPayloadBytes = MaxKillGrantPacketBytes - 1;

        /// <summary>Fixed bytes of a result payload before its notice: version, epoch, intent and stage.</summary>
        public const int KillResultFixedPayloadBytes = 1 + 8 + 8 + 1;

        /// <summary>Fixed bytes of an outcome payload before its notice: version, epoch, requester, intent and stage.</summary>
        public const int KillOutcomeFixedPayloadBytes = 1 + 8 + 8 + 8 + 1;

        /// <summary>
        /// A name typed into the command. The name itself never travels on the
        /// wire, so this only keeps the command's echo bounded and readable.
        /// </summary>
        public static bool TryValidateTargetName(string name, out string reason)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                reason = "no player name was given";
                return false;
            }

            if (name.Length > MaxKillNameCharacters)
            {
                reason = $"the player name is longer than {MaxKillNameCharacters} characters";
                return false;
            }

            for (int index = 0; index < name.Length; index++)
            {
                if (char.IsControl(name[index]))
                {
                    reason = "the player name contains a control character";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// Resolve the matches a name produced to the one owner a kill may target.
        /// Ambiguity is refused rather than guessed: killing the wrong peer is not
        /// recoverable, and two Steam personas can share a display name.
        /// </summary>
        public static KillTargetOwner ResolveTargetOwner(
            string requestedName,
            int localMatches,
            int remoteMatches,
            out string failure)
        {
            if (localMatches < 0 || remoteMatches < 0 || localMatches + remoteMatches > 8)
            {
                failure = "Kill refused: the player list is inconsistent.";
                return KillTargetOwner.None;
            }

            if (localMatches + remoteMatches == 0)
            {
                failure = "Player not found: " + requestedName;
                return KillTargetOwner.None;
            }

            if (localMatches > 1 || remoteMatches > 1 || localMatches + remoteMatches > 1)
            {
                failure = "Kill refused: more than one player matches '" +
                    requestedName + "'.";
                return KillTargetOwner.None;
            }

            failure = string.Empty;
            return localMatches == 1 ? KillTargetOwner.LocalPlayer : KillTargetOwner.RemotePlayer;
        }

        /// <summary>Who performs the kill for the resolved target.</summary>
        public static KillIssuerRoute RouteFor(bool issuerIsHost, KillTargetOwner owner)
        {
            switch (owner)
            {
                case KillTargetOwner.LocalPlayer:
                    return KillIssuerRoute.ApplyLocally;
                case KillTargetOwner.RemotePlayer:
                    return issuerIsHost
                        ? KillIssuerRoute.SendGrantToTarget
                        : KillIssuerRoute.SendRequestToHost;
                default:
                    return KillIssuerRoute.None;
            }
        }

        /// <summary>
        /// Host-side admission of a member's kill request. A member can never ask
        /// for its own death this way (that is a local command), and the target must
        /// be a current, admitted member of the same lobby.
        /// </summary>
        public static bool TryValidateKillRequest(
            ulong senderId,
            ulong hostId,
            ulong targetId,
            bool senderIsAdmittedMember,
            bool targetIsCurrentMember,
            out string reason)
        {
            if (senderId == 0UL || hostId == 0UL || targetId == 0UL)
            {
                reason = "identity is missing";
                return false;
            }

            if (senderId == hostId)
            {
                reason = "the host applies its own kills directly";
                return false;
            }

            if (!senderIsAdmittedMember)
            {
                reason = $"sender {senderId} is not an admitted member";
                return false;
            }

            if (targetId == senderId)
            {
                reason = "a member must kill itself locally";
                return false;
            }

            if (!targetIsCurrentMember)
            {
                reason = $"target {targetId} is not a current lobby member";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// Host-side admission of a kill target before a grant is sent, so the
        /// direct and forwarded paths share exactly one rule.
        /// </summary>
        public static bool TryValidateKillTarget(
            ulong targetId,
            ulong localId,
            bool targetIsCurrentMember,
            out string reason)
        {
            if (targetId == 0UL || localId == 0UL)
            {
                reason = "identity is missing";
                return false;
            }

            if (targetId == localId)
            {
                reason = "the host kills itself locally";
                return false;
            }

            if (!targetIsCurrentMember)
            {
                reason = $"target {targetId} is not a current lobby member";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Wire shape of a result notice.</summary>
        public static bool TryValidateKillResultMessage(string message, out string reason)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                reason = "the notice is empty";
                return false;
            }

            if (message.Length > MaxKillResultCharacters)
            {
                reason = $"notice_characters={message.Length} outside 1..{MaxKillResultCharacters}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// The identity every kill-lane frame names: a non-zero session epoch, a
        /// non-zero issuer and a non-zero intent ID. The sender is checked by the
        /// caller against the transport, not here.
        /// </summary>
        public static bool TryValidateIntent(ulong epoch, ulong issuer, ulong intent, out string reason)
        {
            if (epoch == 0UL)
            {
                reason = "the session epoch is missing";
                return false;
            }

            if (issuer == 0UL)
            {
                reason = "identity is missing";
                return false;
            }

            if (intent == 0UL)
            {
                reason = "the intent ID is missing";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>The stages a host reports to an issuer. Queued is the issuer's own state and never travels.</summary>
        public static bool IsHostResultStage(KillIntentStage stage) =>
            stage == KillIntentStage.HostRefused || stage == KillIntentStage.HostApproved ||
            stage == KillIntentStage.Executed || stage == KillIntentStage.TargetRefused;

        /// <summary>The stages a target reports to the host.</summary>
        public static bool IsTargetOutcomeStage(KillIntentStage stage) =>
            stage == KillIntentStage.Executed || stage == KillIntentStage.TargetRefused;

        /// <summary>
        /// What the target reports for a grant. A death that started counts as
        /// executed even when the native call then failed, because the death is
        /// running on the character; only a death that never started is refused.
        /// </summary>
        public static KillIntentStage OutcomeStage(bool applied, bool deathStarted) =>
            applied || deathStarted ? KillIntentStage.Executed : KillIntentStage.TargetRefused;

        /// <summary>User-visible explanation of a refused local kill.</summary>
        public static string Describe(KillRefusal refusal)
        {
            switch (refusal)
            {
                case KillRefusal.NoLocalCharacter:
                    return "The local Steam-ID character is unavailable.";
                case KillRefusal.GameNotReady:
                    return "Kill requires an active game.";
                case KillRefusal.AlreadyDead:
                    return "The player is already dead.";
                case KillRefusal.SequenceInProgress:
                    return "Kill is unavailable during the current transition.";
                case KillRefusal.DeathInProgress:
                    return "A death is already in progress.";
                case KillRefusal.RemoteApplyActive:
                    return "Kill is unavailable while remote state is being applied.";
                case KillRefusal.NotApplied:
                    return "The native death did not start; the kill was not applied.";
                case KillRefusal.PlayerUnavailable:
                    return "That player's network session is no longer available.";
                default:
                    return string.Empty;
            }
        }
    }
}
