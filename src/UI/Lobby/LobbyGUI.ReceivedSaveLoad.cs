using System;
using GraveyardKeeperCoop.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.UI
{
    public partial class LobbyGUI
    {
        private bool IsReceivedSaveFailureOwnerCurrent(
            LobbyGUI expectedLobbyGui,
            Multiplayer.WorldEntryLoadAttempt attempt,
            Multiplayer.GameLoadSync loadSync,
            Network.SteamP2PManager transport,
            Network.SteamLobbyManager lobby,
            CSteamID actor,
            Multiplayer.JoinerProfileManager profiles,
            object profileAttempt,
            Func<bool> capturedTargetCurrent,
            bool allowRetiredRunningJoin = false,
            bool allowNativeReadRecovery = false,
            Multiplayer.Operations.ActorOperationSessionBinding recoverySession = null)
        {
            if (attempt == null || !ReferenceEquals(Instance, expectedLobbyGui) ||
                !ReferenceEquals(pendingWorldEntryAttempt, attempt) ||
                actor == CSteamID.Nil || !attempt.Contains(actor.m_SteamID) ||
                !ReferenceEquals(Multiplayer.GameLoadSync.Instance, loadSync) ||
                !ReferenceEquals(Network.SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(Network.SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID.m_SteamID != attempt.LobbyId)
                return false;

            // These reads can enter Steam/transport/target callbacks. Perform
            // them before the final passive identity check so callback-driven
            // replacements cannot inherit this failure's UI cleanup authority.
            bool currentLobbyOwner = lobby.GetLobbyOwner().m_SteamID == attempt.HostSteamId;
            bool transportOwnsAttempt = transport.IsCurrentWorldEntryAttempt(attempt) ||
                transport.IsRunningGameJoinCleanupTarget(attempt) ||
                (allowNativeReadRecovery &&
                 transport.IsWorldEntryNativeReadRecoveryOwner(attempt, recoverySession)) ||
                (allowRetiredRunningJoin &&
                 transport.IsRetiredRunningGameJoinAttempt(attempt));
            bool targetCurrent = capturedTargetCurrent == null || capturedTargetCurrent();
            bool currentActor = SteamUser.GetSteamID() == actor;

            return currentActor && currentLobbyOwner && transportOwnsAttempt && targetCurrent &&
                ReferenceEquals(Instance, expectedLobbyGui) &&
                ReferenceEquals(pendingWorldEntryAttempt, attempt) &&
                ReferenceEquals(Multiplayer.GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(Network.SteamP2PManager.Instance, transport) &&
                ReferenceEquals(Network.SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                (profiles == null ||
                 (ReferenceEquals(Multiplayer.JoinerProfileManager.Instance, profiles) &&
                  ReferenceEquals(profiles.PreparedCharacterLoadAttempt, profileAttempt))) &&
                (ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                 transport.IsRunningGameJoinCleanupTarget(attempt) ||
                 (allowNativeReadRecovery &&
                  transport.IsWorldEntryNativeReadRecoveryOwner(attempt, recoverySession)) ||
                 (allowRetiredRunningJoin &&
                  transport.IsRetiredRunningGameJoinAttempt(attempt)));
        }

        private bool IsReceivedSaveRecoveryTargetCurrent(
            LobbyGUI expectedLobbyGui,
            Multiplayer.WorldEntryLoadAttempt attempt,
            Multiplayer.GameLoadSync loadSync,
            Network.SteamP2PManager transport,
            Network.SteamLobbyManager lobby,
            CSteamID actor,
            Multiplayer.JoinerProfileManager profiles,
            object profileAttempt,
            Func<bool> capturedTargetCurrent,
            bool allowRetiredRunningJoin,
            bool allowNativeReadRecovery = false,
            Multiplayer.Operations.ActorOperationSessionBinding recoverySession = null)
        {
            try
            {
                bool currentLobbyOwner = lobby?.GetLobbyOwner().m_SteamID == attempt?.HostSteamId;
                bool transportOwnsAttempt =
                    transport?.IsCurrentWorldEntryAttempt(attempt) == true ||
                    transport?.IsRunningGameJoinCleanupTarget(attempt) == true ||
                    (allowNativeReadRecovery &&
                     transport?.IsWorldEntryNativeReadRecoveryOwner(
                         attempt, recoverySession) == true) ||
                    (allowRetiredRunningJoin &&
                     transport?.IsRetiredRunningGameJoinAttempt(attempt) == true);
                bool targetCurrent = capturedTargetCurrent == null || capturedTargetCurrent();
                bool currentActor = SteamUser.GetSteamID() == actor;
                return currentActor && currentLobbyOwner && targetCurrent &&
                    ReferenceEquals(Instance, expectedLobbyGui) &&
                    pendingWorldEntryAttempt == null && !saveLoadHandoffClaimed &&
                    actor != CSteamID.Nil && attempt?.Contains(actor.m_SteamID) == true &&
                    ReferenceEquals(Multiplayer.GameLoadSync.Instance, loadSync) &&
                    ReferenceEquals(Network.SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(Network.SteamLobbyManager.Instance, lobby) &&
                    lobby?.IsInLobby == true &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    transportOwnsAttempt &&
                    (ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                     transport.IsRunningGameJoinCleanupTarget(attempt) ||
                     (allowNativeReadRecovery &&
                      transport.IsWorldEntryNativeReadRecoveryOwner(
                          attempt, recoverySession)) ||
                     (allowRetiredRunningJoin &&
                      transport.IsRetiredRunningGameJoinAttempt(attempt))) &&
                    (profiles == null ||
                     (ReferenceEquals(Multiplayer.JoinerProfileManager.Instance, profiles) &&
                      ReferenceEquals(profiles.PreparedCharacterLoadAttempt, profileAttempt)));
            }
            catch { return false; }
        }

        // Implemented outside the harness-linked sources (LobbyGUI.TitleBackdrop.cs).
        partial void RestoreTitleBackdropAfterFailedLoad();

        private bool OnReceivedSaveLoadFailure(
            LobbyGUI expectedLobbyGui,
            Multiplayer.WorldEntryLoadAttempt failedAttempt,
            Multiplayer.GameLoadSync loadSync,
            Network.SteamP2PManager transport,
            Network.SteamLobbyManager lobby,
            CSteamID actor,
            Multiplayer.JoinerProfileManager profiles,
            object profileAttempt,
            Func<bool> capturedTargetCurrent,
            string error,
            bool presentationAlreadyPrepared = true,
            bool allowNativeReadRecovery = false,
            Multiplayer.Operations.ActorOperationSessionBinding recoverySession = null)
        {
            bool isCurrent = presentationAlreadyPrepared
                ? IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession)
                : IsPendingSaveLoadCurrent(failedAttempt) &&
                    IsReceivedSaveFailureOwnerCurrent(
                        expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                        profiles, profileAttempt, capturedTargetCurrent,
                        allowNativeReadRecovery: allowNativeReadRecovery,
                        recoverySession: recoverySession);
            if (!isCurrent)
                return false;

            bool isRunningJoin = transport?.IsRunningGameJoinCleanupTarget(failedAttempt) == true;
            CoopMod.Logger.LogError($"[UI] Save transfer error: {error}");
            ChatManager.AddMessage($"[System] Error: {error}");
            if (!IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession))
                return false;

            loadSync?.AbortClientLoadPresentation(
                failedAttempt,
                () => IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession));
            if (!IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession))
                return false;

            bool runningJoinRetired = false;
            if (isRunningJoin && ReferenceEquals(transport, Network.SteamP2PManager.Instance) &&
                transport.IsRunningGameJoinCleanupTarget(failedAttempt))
            {
                runningJoinRetired =
                    transport.CancelPendingRunningGameJoin(failedAttempt);
                if (!runningJoinRetired &&
                    !transport.IsCurrentWorldEntryAttempt(failedAttempt))
                    return false;
            }
            if (!IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowRetiredRunningJoin: runningJoinRetired,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession))
                return false;

            Multiplayer.SaveTransferManager.OnSaveReceived -= OnSaveDataReceived;
            Multiplayer.SaveTransferManager.OnTransferProgress -= OnSaveTransferProgress;
            Multiplayer.SaveTransferManager.OnTransferError -= OnSaveTransferError;
            if (!IsReceivedSaveFailureOwnerCurrent(
                    expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                    profiles, profileAttempt, capturedTargetCurrent,
                    allowRetiredRunningJoin: runningJoinRetired,
                    allowNativeReadRecovery: allowNativeReadRecovery,
                    recoverySession: recoverySession))
                return false;

            pendingWorldEntryAttempt = null;
            saveLoadHandoffClaimed = false;
            pendingRunningGameJoin = false;

            bool IsRecoveryTargetCurrent() => IsReceivedSaveRecoveryTargetCurrent(
                expectedLobbyGui, failedAttempt, loadSync, transport, lobby, actor,
                profiles, profileAttempt, capturedTargetCurrent, runningJoinRetired,
                allowNativeReadRecovery, recoverySession);
            if (!MainGame.game_started && IsRecoveryTargetCurrent())
            {
                // The client is already admitted to this lobby. Re-show its
                // existing view after the load screen instead of reopening the
                // host setup path, which creates a new lobby and resets the
                // read-only save list and Ready roster. The loading screen hid
                // the title backdrop when it faded in; put it back behind the
                // lobby instead of leaving it on black.
                RestoreTitleBackdropAfterFailedLoad();
                ShowChatInput();
                if (!MainGame.game_started && IsRecoveryTargetCurrent())
                    UpdateStartButtonText();
            }
            return MainGame.game_started || IsRecoveryTargetCurrent();
        }
    }
}
