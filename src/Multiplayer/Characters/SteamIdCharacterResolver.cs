using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    /// <summary>
    /// Game-facing adapter for the dependency-free canonical character registry.
    /// A live WorldGameObject can be resolved only for the local Steam-ID handle.
    /// Remote handles intentionally have no presentation-object escape hatch.
    /// </summary>
    internal static class SteamIdCharacterResolver
    {
        private static readonly SteamIdCharacterRegistry Registry =
            new SteamIdCharacterRegistry();

        internal static ulong SessionGeneration => Registry.SessionGeneration;
        internal static ulong LocalSteamId => Registry.LocalSteamId;

        /// <summary>
        /// The current holder incarnation of an actor for a workstation or vendor lease: its Steam ID with the
        /// session and admission generations the registry issued. False for an actor the registry does not hold.
        /// </summary>
        internal static bool TryResolveWorkstationHolder(ulong actorSteamId, out WorkstationHolder holder)
        {
            holder = default(WorkstationHolder);
            if (!Registry.TryResolve(actorSteamId, out SteamIdCharacterHandle handle, out _) || handle == null ||
                !Registry.TryCaptureActorContext(handle, out CharacterActorContext context, out _) || context == null)
                return false;
            holder = new WorkstationHolder(context.SteamId, context.SessionGeneration, context.AdmissionGeneration);
            return holder.IsValid;
        }
        internal static bool IsSessionActive => Registry.IsSessionActive;

        /// <summary>
        /// Passive identity fence used after the final native account query.
        /// It checks only the local registry's pinned session and admission
        /// continuation and never calls Steam APIs or caller code.
        /// </summary>
        internal static bool IsPassivelyCurrent(
            SteamIdCharacterHandle expectedHandle,
            CharacterHandleContinuation continuation,
            ulong expectedSessionGeneration)
        {
            return expectedHandle != null && continuation != null &&
                expectedSessionGeneration != 0UL &&
                Registry.IsSessionActive &&
                Registry.SessionGeneration == expectedSessionGeneration &&
                Registry.LocalSteamId == expectedHandle.SteamId &&
                Registry.TryResume(continuation,
                    out SteamIdCharacterHandle currentHandle, out _) &&
                ReferenceEquals(currentHandle, expectedHandle);
        }

        public static bool TryBeginLocalSession(
            out SteamIdCharacterHandle localHandle,
            out CharacterHandleFailure failure)
        {
            localHandle = null;
            if (!SteamManager.Initialized)
            {
                failure = CharacterHandleFailure.InvalidSteamId;
                return false;
            }

            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            // Beginning a lobby is an explicit authority-lifecycle boundary.
            // Rotate even for the same account so menu/offline continuations can
            // never become valid inside the new lobby.
            Registry.EndSession();
            return Registry.TryBeginSession(
                localSteamId,
                out localHandle,
                out failure);
        }

        public static bool TryAdmit(
            CSteamID actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (actorSteamId == CSteamID.Nil)
            {
                failure = CharacterHandleFailure.InvalidSteamId;
                return false;
            }

            return Registry.TryAdmit(
                actorSteamId.m_SteamID,
                out handle,
                out failure);
        }

        public static bool TryResolve(
            CSteamID actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (actorSteamId == CSteamID.Nil)
            {
                failure = CharacterHandleFailure.InvalidSteamId;
                return false;
            }

            return Registry.TryResolve(
                actorSteamId.m_SteamID,
                out handle,
                out failure);
        }

        /// <summary>
        /// Resolve a bare Steam ID that is not available as a native
        /// <c>CSteamID</c>, for callers that hold a durable identity. Resolution
        /// proves only that the character is admitted to the current session; it
        /// is not mutation authority.
        /// </summary>
        public static bool TryResolve(
            ulong actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (actorSteamId == 0UL)
            {
                failure = CharacterHandleFailure.InvalidSteamId;
                return false;
            }

            return Registry.TryResolve(actorSteamId, out handle, out failure);
        }

        public static bool TryResolveLocal(
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            ulong localSteamId = Registry.LocalSteamId;
            if (localSteamId == 0UL)
            {
                failure = CharacterHandleFailure.SessionNotActive;
                return false;
            }
            if (!TryValidateLocalSteamAccount(localSteamId, out failure))
                return false;

            return Registry.TryResolve(
                localSteamId,
                out handle,
                out failure);
        }

        public static bool TryCapture(
            SteamIdCharacterHandle handle,
            out CharacterHandleContinuation continuation,
            out CharacterHandleFailure failure)
        {
            return Registry.TryCapture(
                handle,
                out continuation,
                out failure);
        }

        public static bool TryCaptureActorContext(
            SteamIdCharacterHandle handle,
            out CharacterActorContext context,
            out CharacterHandleFailure failure)
        {
            return Registry.TryCaptureActorContext(
                handle,
                out context,
                out failure);
        }

        public static bool TryResume(
            CharacterHandleContinuation continuation,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            return Registry.TryResume(
                continuation,
                out handle,
                out failure);
        }

        public static bool TryResolveLocalWorldObject(
            SteamIdCharacterHandle handle,
            out WorldGameObject player,
            out CharacterHandleFailure failure)
        {
            player = null;
            if (!Registry.TryResolve(
                    handle,
                    out SteamIdCharacterHandle canonical,
                    out failure))
            {
                return false;
            }
            if (canonical.SteamId != Registry.LocalSteamId)
            {
                failure = CharacterHandleFailure.NotLocalCharacter;
                return false;
            }
            if (!TryValidateLocalSteamAccount(canonical.SteamId, out failure))
                return false;

            player = MainGame.me?.player;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            WorldGameObject registeredLocal =
                coop != null && coop.IsOnlineCoopEnabled
                    ? coop.LocalPlayerComponent?.wgo
                    : null;
            if (registeredLocal != null &&
                !object.ReferenceEquals(registeredLocal, player))
            {
                player = null;
                failure = CharacterHandleFailure.LiveCharacterUnavailable;
                return false;
            }
            if (player == null || player.data == null)
            {
                player = null;
                failure = CharacterHandleFailure.LiveCharacterUnavailable;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        public static bool TryResolveCurrentLocalWorldObject(
            out SteamIdCharacterHandle handle,
            out WorldGameObject player,
            out CharacterHandleFailure failure)
        {
            player = null;
            if (!TryResolveLocal(out handle, out failure))
                return false;
            return TryResolveLocalWorldObject(handle, out player, out failure);
        }

        /// <summary>
        /// Resolve the local save Item only as a pre-spawn installation target.
        /// The caller must independently validate the prepared character record
        /// and campaign revision before writing it.
        /// </summary>
        public static bool TryResolveLocalSaveInstallTarget(
            SteamIdCharacterHandle handle,
            out Item savedPlayer,
            out CharacterHandleFailure failure)
        {
            savedPlayer = null;
            if (!Registry.TryResolve(
                    handle,
                    out SteamIdCharacterHandle canonical,
                    out failure))
            {
                return false;
            }
            if (canonical.SteamId != Registry.LocalSteamId)
            {
                failure = CharacterHandleFailure.NotLocalCharacter;
                return false;
            }
            if (!TryValidateLocalSteamAccount(canonical.SteamId, out failure))
                return false;

            savedPlayer = MainGame.me?.save?.GetSavedPlayerInventory();
            if (savedPlayer == null)
            {
                failure = CharacterHandleFailure.SaveCharacterUnavailable;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        public static bool IsLocalWorldObject(
            SteamIdCharacterHandle handle,
            WorldGameObject candidate)
        {
            return candidate != null &&
                   TryResolveLocalWorldObject(
                       handle,
                       out WorldGameObject player,
                       out CharacterHandleFailure _) &&
                   object.ReferenceEquals(candidate, player);
        }

        public static void Revoke(CSteamID actorSteamId)
        {
            if (actorSteamId != CSteamID.Nil)
            {
                Registry.TryRevoke(
                    actorSteamId.m_SteamID,
                    out CharacterHandleFailure _);
            }
        }

        public static void EndSession()
        {
            Registry.EndSession();
        }

        private static bool TryValidateLocalSteamAccount(
            ulong expectedSteamId,
            out CharacterHandleFailure failure)
        {
            if (!SteamManager.Initialized)
            {
                failure = CharacterHandleFailure.InvalidSteamId;
                return false;
            }
            if (SteamUser.GetSteamID().m_SteamID != expectedSteamId)
            {
                failure = CharacterHandleFailure.DifferentLocalActor;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }
    }
}
