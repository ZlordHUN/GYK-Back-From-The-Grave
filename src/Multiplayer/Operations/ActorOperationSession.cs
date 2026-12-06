using System;
using System.Globalization;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    public enum ActorOperationSessionRole
    {
        Host,
        Client
    }

    public enum ActorOperationSessionFailure
    {
        None,
        InvalidLobbyId,
        InvalidLocalActorSteamId,
        InvalidHostSteamId,
        InvalidAuthenticatedOwner,
        LocalActorIsNotHost,
        LocalActorIsHost,
        MissingPublisherMetadata,
        MalformedPublisherMetadata,
        InvalidPublisherSteamId,
        PublisherMismatch,
        MissingEpochMetadata,
        MalformedEpochMetadata,
        InvalidEpoch,
        EntropyUnavailable,
        SessionUnavailable,
        LobbyMismatch,
        LocalActorMismatch,
        HostMismatch,
        RoleMismatch,
        EpochChanged
    }

    /// <summary>
    /// Immutable host/lobby binding for one application-level multiplayer
    /// session. The epoch is independent of transport routes, diagnostics,
    /// character admissions, and feature revisions.
    /// </summary>
    public sealed class ActorOperationSessionBinding
    {
        internal ActorOperationSessionBinding(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong hostSteamId,
            ulong epoch,
            ActorOperationSessionRole role)
        {
            LobbyId = lobbyId;
            LocalActorSteamId = localActorSteamId;
            HostSteamId = hostSteamId;
            Epoch = epoch;
            Role = role;
        }

        public ulong LobbyId { get; }
        public ulong LocalActorSteamId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ActorOperationSessionRole Role { get; }
        public string EncodedPublisherSteamId =>
            ActorOperationSession.FormatPublisherSteamId(HostSteamId);
        public string EncodedEpoch => ActorOperationSession.FormatEpoch(Epoch);
    }

    /// <summary>
    /// Root source for actor-operation application epochs. Only the current
    /// lobby owner can create an epoch. A client can only install the strict
    /// owner-authored lobby value while the owner remains unchanged across the
    /// metadata read and the canonical publisher field names that exact owner.
    /// This prevents Steam lobby data retained across an ownership transfer from
    /// being rebound to the successor as though the successor had authored it.
    /// </summary>
    public static class ActorOperationSession
    {
        public const string LobbyDataKey = "actor_session_epoch";
        public const string LobbyPublisherDataKey = "actor_session_publisher";
        public const int EncodedEpochLength = 16;
        public const int EncodedPublisherSteamIdLength = 16;

        private const int MaximumEntropyAttempts = 8;
        private static readonly object Sync = new object();
        private static ActorOperationSessionBinding current;

        public static bool TryCreateHost(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong currentLobbyOwnerSteamId,
            out ActorOperationSessionBinding binding,
            out ActorOperationSessionFailure failure)
        {
            binding = null;
            failure = ValidateCommonIds(
                lobbyId,
                localActorSteamId,
                currentLobbyOwnerSteamId);
            if (failure != ActorOperationSessionFailure.None)
                return false;
            if (localActorSteamId != currentLobbyOwnerSteamId)
            {
                failure = ActorOperationSessionFailure.LocalActorIsNotHost;
                return false;
            }

            lock (Sync)
            {
                if (current != null)
                {
                    if (!TryMatchBinding(
                            current,
                            lobbyId,
                            localActorSteamId,
                            currentLobbyOwnerSteamId,
                            ActorOperationSessionRole.Host,
                            out failure))
                    {
                        return false;
                    }

                    binding = current;
                    return true;
                }

                if (!TryCreateEpoch(out ulong epoch))
                {
                    failure = ActorOperationSessionFailure.EntropyUnavailable;
                    return false;
                }

                current = new ActorOperationSessionBinding(
                    lobbyId,
                    localActorSteamId,
                    currentLobbyOwnerSteamId,
                    epoch,
                    ActorOperationSessionRole.Host);
                binding = current;
                failure = ActorOperationSessionFailure.None;
                return true;
            }
        }

        public static bool TryInstallClientFromOwnerMetadata(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong ownerBeforeMetadataRead,
            ulong ownerAfterMetadataRead,
            string encodedPublisherSteamId,
            string encodedEpoch,
            out ActorOperationSessionBinding binding,
            out ActorOperationSessionFailure failure)
        {
            binding = null;
            failure = ValidateStableOwner(
                lobbyId,
                localActorSteamId,
                ownerBeforeMetadataRead,
                ownerAfterMetadataRead);
            if (failure != ActorOperationSessionFailure.None)
                return false;
            if (localActorSteamId == ownerBeforeMetadataRead)
            {
                failure = ActorOperationSessionFailure.LocalActorIsHost;
                return false;
            }
            if (!TryValidatePublisherMetadata(
                    ownerBeforeMetadataRead,
                    encodedPublisherSteamId,
                    out failure))
            {
                return false;
            }
            if (!TryParseEpoch(encodedEpoch, out ulong epoch, out failure))
                return false;

            lock (Sync)
            {
                if (current != null)
                {
                    if (!TryMatchBinding(
                            current,
                            lobbyId,
                            localActorSteamId,
                            ownerBeforeMetadataRead,
                            ActorOperationSessionRole.Client,
                            out failure))
                    {
                        return false;
                    }
                    if (current.Epoch != epoch)
                    {
                        failure = ActorOperationSessionFailure.EpochChanged;
                        return false;
                    }

                    binding = current;
                    return true;
                }

                current = new ActorOperationSessionBinding(
                    lobbyId,
                    localActorSteamId,
                    ownerBeforeMetadataRead,
                    epoch,
                    ActorOperationSessionRole.Client);
                binding = current;
                failure = ActorOperationSessionFailure.None;
                return true;
            }
        }

        public static bool TryValidateOwnerMetadata(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong ownerBeforeMetadataRead,
            ulong ownerAfterMetadataRead,
            string encodedPublisherSteamId,
            string encodedEpoch,
            out ActorOperationSessionBinding binding,
            out ActorOperationSessionFailure failure)
        {
            binding = null;
            failure = ValidateStableOwner(
                lobbyId,
                localActorSteamId,
                ownerBeforeMetadataRead,
                ownerAfterMetadataRead);
            if (failure != ActorOperationSessionFailure.None)
                return false;
            if (!TryValidatePublisherMetadata(
                    ownerBeforeMetadataRead,
                    encodedPublisherSteamId,
                    out failure))
            {
                return false;
            }
            if (!TryParseEpoch(encodedEpoch, out ulong epoch, out failure))
                return false;

            lock (Sync)
            {
                if (current == null)
                {
                    failure = ActorOperationSessionFailure.SessionUnavailable;
                    return false;
                }
                if (!TryMatchBinding(
                        current,
                        lobbyId,
                        localActorSteamId,
                        ownerBeforeMetadataRead,
                        current.Role,
                        out failure))
                {
                    return false;
                }
                if ((current.Role == ActorOperationSessionRole.Host &&
                     localActorSteamId != ownerBeforeMetadataRead) ||
                    (current.Role == ActorOperationSessionRole.Client &&
                     localActorSteamId == ownerBeforeMetadataRead))
                {
                    failure = ActorOperationSessionFailure.RoleMismatch;
                    return false;
                }
                if (current.Epoch != epoch)
                {
                    failure = ActorOperationSessionFailure.EpochChanged;
                    return false;
                }

                binding = current;
                failure = ActorOperationSessionFailure.None;
                return true;
            }
        }

        public static bool TryGetCurrent(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong currentLobbyOwnerSteamId,
            out ActorOperationSessionBinding binding,
            out ActorOperationSessionFailure failure)
        {
            binding = null;
            failure = ValidateCommonIds(
                lobbyId,
                localActorSteamId,
                currentLobbyOwnerSteamId);
            if (failure != ActorOperationSessionFailure.None)
                return false;

            lock (Sync)
            {
                if (current == null)
                {
                    failure = ActorOperationSessionFailure.SessionUnavailable;
                    return false;
                }
                if (!TryMatchBinding(
                        current,
                        lobbyId,
                        localActorSteamId,
                        currentLobbyOwnerSteamId,
                        current.Role,
                        out failure))
                {
                    return false;
                }

                binding = current;
                failure = ActorOperationSessionFailure.None;
                return true;
            }
        }

        /// <summary>
        /// Passive lifetime lookup only. This does not validate a current Steam
        /// owner and is not authorization to send/apply state. Menu retry scopes
        /// use it to survive a temporarily unavailable owner read without ever
        /// adopting a replacement application epoch.
        /// </summary>
        internal static bool TryGetLocalBinding(ulong lobbyId, ulong localActorSteamId,
            out ActorOperationSessionBinding binding)
        {
            lock (Sync)
            {
                binding = current;
                if (binding != null && binding.LobbyId == lobbyId && binding.LocalActorSteamId == localActorSteamId)
                    return true;
                binding = null;
                return false;
            }
        }

        /// <summary>
        /// Capture the existing application lifetime before callback-capable
        /// account/owner queries. This is not authorization: the caller must
        /// subsequently validate both native identities against this exact binding.
        /// </summary>
        internal static bool TryGetLobbyBinding(ulong lobbyId, out ActorOperationSessionBinding binding)
        {
            lock (Sync)
            {
                binding = current;
                if (binding != null && binding.LobbyId == lobbyId) return true;
                binding = null;
                return false;
            }
        }

        public static bool TryClear(
            ulong lobbyId,
            out ActorOperationSessionFailure failure)
        {
            if (lobbyId == 0UL)
            {
                failure = ActorOperationSessionFailure.InvalidLobbyId;
                return false;
            }

            lock (Sync)
            {
                if (current == null)
                {
                    failure = ActorOperationSessionFailure.None;
                    return true;
                }
                if (current.LobbyId != lobbyId)
                {
                    failure = ActorOperationSessionFailure.LobbyMismatch;
                    return false;
                }

                current = null;
                failure = ActorOperationSessionFailure.None;
                return true;
            }
        }

        public static bool TryParseEpoch(
            string encodedEpoch,
            out ulong epoch,
            out ActorOperationSessionFailure failure)
        {
            epoch = 0UL;
            if (string.IsNullOrEmpty(encodedEpoch))
            {
                failure = ActorOperationSessionFailure.MissingEpochMetadata;
                return false;
            }
            if (encodedEpoch.Length != EncodedEpochLength)
            {
                failure = ActorOperationSessionFailure.MalformedEpochMetadata;
                return false;
            }

            for (int i = 0; i < encodedEpoch.Length; i++)
            {
                char character = encodedEpoch[i];
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    failure = ActorOperationSessionFailure.MalformedEpochMetadata;
                    return false;
                }
            }

            if (!ulong.TryParse(
                    encodedEpoch,
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out epoch))
            {
                failure = ActorOperationSessionFailure.MalformedEpochMetadata;
                return false;
            }
            if (epoch == 0UL)
            {
                failure = ActorOperationSessionFailure.InvalidEpoch;
                return false;
            }

            failure = ActorOperationSessionFailure.None;
            return true;
        }

        public static bool TryParsePublisherSteamId(
            string encodedPublisherSteamId,
            out ulong publisherSteamId,
            out ActorOperationSessionFailure failure)
        {
            publisherSteamId = 0UL;
            if (string.IsNullOrEmpty(encodedPublisherSteamId))
            {
                failure =
                    ActorOperationSessionFailure.MissingPublisherMetadata;
                return false;
            }
            if (encodedPublisherSteamId.Length !=
                EncodedPublisherSteamIdLength)
            {
                failure =
                    ActorOperationSessionFailure.MalformedPublisherMetadata;
                return false;
            }

            for (int i = 0; i < encodedPublisherSteamId.Length; i++)
            {
                char character = encodedPublisherSteamId[i];
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                {
                    failure = ActorOperationSessionFailure
                        .MalformedPublisherMetadata;
                    return false;
                }
            }

            if (!ulong.TryParse(
                    encodedPublisherSteamId,
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out publisherSteamId))
            {
                failure = ActorOperationSessionFailure
                    .MalformedPublisherMetadata;
                return false;
            }
            if (publisherSteamId == 0UL)
            {
                failure =
                    ActorOperationSessionFailure.InvalidPublisherSteamId;
                return false;
            }

            failure = ActorOperationSessionFailure.None;
            return true;
        }

        public static string FormatEpoch(ulong epoch)
        {
            if (epoch == 0UL)
                throw new ArgumentOutOfRangeException(nameof(epoch));
            return epoch.ToString("x16", CultureInfo.InvariantCulture);
        }

        public static string FormatPublisherSteamId(ulong publisherSteamId)
        {
            if (publisherSteamId == 0UL)
                throw new ArgumentOutOfRangeException(nameof(publisherSteamId));
            return publisherSteamId.ToString(
                "x16",
                CultureInfo.InvariantCulture);
        }

        public static string GetDiagnosticCode(
            ActorOperationSessionFailure failure)
        {
            switch (failure)
            {
                case ActorOperationSessionFailure.None:
                    return "actor_session.ok";
                case ActorOperationSessionFailure.InvalidLobbyId:
                    return "actor_session.invalid_lobby";
                case ActorOperationSessionFailure.InvalidLocalActorSteamId:
                    return "actor_session.invalid_local_actor";
                case ActorOperationSessionFailure.InvalidHostSteamId:
                    return "actor_session.invalid_host";
                case ActorOperationSessionFailure.InvalidAuthenticatedOwner:
                    return "actor_session.unstable_owner";
                case ActorOperationSessionFailure.LocalActorIsNotHost:
                    return "actor_session.local_actor_not_host";
                case ActorOperationSessionFailure.LocalActorIsHost:
                    return "actor_session.local_actor_is_host";
                case ActorOperationSessionFailure.MissingPublisherMetadata:
                    return "actor_session.missing_publisher";
                case ActorOperationSessionFailure.MalformedPublisherMetadata:
                    return "actor_session.malformed_publisher";
                case ActorOperationSessionFailure.InvalidPublisherSteamId:
                    return "actor_session.invalid_publisher";
                case ActorOperationSessionFailure.PublisherMismatch:
                    return "actor_session.publisher_mismatch";
                case ActorOperationSessionFailure.MissingEpochMetadata:
                    return "actor_session.missing_epoch";
                case ActorOperationSessionFailure.MalformedEpochMetadata:
                    return "actor_session.malformed_epoch";
                case ActorOperationSessionFailure.InvalidEpoch:
                    return "actor_session.invalid_epoch";
                case ActorOperationSessionFailure.EntropyUnavailable:
                    return "actor_session.entropy_unavailable";
                case ActorOperationSessionFailure.SessionUnavailable:
                    return "actor_session.unavailable";
                case ActorOperationSessionFailure.LobbyMismatch:
                    return "actor_session.lobby_mismatch";
                case ActorOperationSessionFailure.LocalActorMismatch:
                    return "actor_session.local_actor_mismatch";
                case ActorOperationSessionFailure.HostMismatch:
                    return "actor_session.host_mismatch";
                case ActorOperationSessionFailure.RoleMismatch:
                    return "actor_session.role_mismatch";
                case ActorOperationSessionFailure.EpochChanged:
                    return "actor_session.epoch_changed";
                default:
                    return "actor_session.unknown";
            }
        }

        private static ActorOperationSessionFailure ValidateCommonIds(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong hostSteamId)
        {
            if (lobbyId == 0UL)
                return ActorOperationSessionFailure.InvalidLobbyId;
            if (localActorSteamId == 0UL)
                return ActorOperationSessionFailure.InvalidLocalActorSteamId;
            if (hostSteamId == 0UL)
                return ActorOperationSessionFailure.InvalidHostSteamId;
            return ActorOperationSessionFailure.None;
        }

        private static ActorOperationSessionFailure ValidateStableOwner(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong ownerBeforeMetadataRead,
            ulong ownerAfterMetadataRead)
        {
            ActorOperationSessionFailure failure = ValidateCommonIds(
                lobbyId,
                localActorSteamId,
                ownerBeforeMetadataRead);
            if (failure != ActorOperationSessionFailure.None)
                return failure;
            if (ownerAfterMetadataRead == 0UL ||
                ownerBeforeMetadataRead != ownerAfterMetadataRead)
            {
                return ActorOperationSessionFailure.InvalidAuthenticatedOwner;
            }
            return ActorOperationSessionFailure.None;
        }

        private static bool TryValidatePublisherMetadata(
            ulong authenticatedOwnerSteamId,
            string encodedPublisherSteamId,
            out ActorOperationSessionFailure failure)
        {
            if (!TryParsePublisherSteamId(
                    encodedPublisherSteamId,
                    out ulong publisherSteamId,
                    out failure))
            {
                return false;
            }
            if (publisherSteamId != authenticatedOwnerSteamId)
            {
                failure = ActorOperationSessionFailure.PublisherMismatch;
                return false;
            }

            failure = ActorOperationSessionFailure.None;
            return true;
        }

        private static bool TryMatchBinding(
            ActorOperationSessionBinding binding,
            ulong lobbyId,
            ulong localActorSteamId,
            ulong hostSteamId,
            ActorOperationSessionRole expectedRole,
            out ActorOperationSessionFailure failure)
        {
            if (binding.LobbyId != lobbyId)
            {
                failure = ActorOperationSessionFailure.LobbyMismatch;
                return false;
            }
            if (binding.LocalActorSteamId != localActorSteamId)
            {
                failure = ActorOperationSessionFailure.LocalActorMismatch;
                return false;
            }
            if (binding.HostSteamId != hostSteamId)
            {
                failure = ActorOperationSessionFailure.HostMismatch;
                return false;
            }
            if (binding.Role != expectedRole)
            {
                failure = ActorOperationSessionFailure.RoleMismatch;
                return false;
            }

            failure = ActorOperationSessionFailure.None;
            return true;
        }

        private static bool TryCreateEpoch(out ulong epoch)
        {
            epoch = 0UL;
            var bytes = new byte[sizeof(ulong)];
            try
            {
                using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                {
                    if (random == null)
                        return false;
                    for (int attempt = 0;
                         attempt < MaximumEntropyAttempts;
                         attempt++)
                    {
                        random.GetBytes(bytes);
                        epoch = BitConverter.ToUInt64(bytes, 0);
                        if (epoch != 0UL)
                            return true;
                    }
                }
            }
            catch (Exception)
            {
                epoch = 0UL;
            }

            return false;
        }
    }
}
