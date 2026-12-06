using System;
using System.Collections;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        // Implemented by the production party-convergence partial. A harness that
        // compiles this file without that partial keeps the previous install path.
        partial void TryRecordReceivedPartyCheckpointLoad(
            TypedCheckpointCustody custody, TypedCheckpointCharacter localCharacter,
            CharacterHandleContinuation preparation, object installAttempt,
            MainGame game, GameSave save, Item target, GameRes parameters,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt worldEntryAttempt,
            Func<bool> installationCurrent, Func<bool> passiveInstallationCurrent,
            Action<object> capturePublicationToken);
        partial void TryRevokeReceivedPartyCheckpointLoad(
            TypedCheckpointCustody custody, TypedCheckpointCharacter localCharacter,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt worldEntryAttempt, object publicationToken);
        private sealed class PreparedRestoreContinuationBinding
        {
            internal readonly object Attempt;
            internal readonly CharacterHandleContinuation Preparation;
            internal readonly JoinerProfile InitialProfile;
            internal JoinerProfile Profile;
            internal bool TypedProfilePromoted;

            internal PreparedRestoreContinuationBinding(object attempt,
                CharacterHandleContinuation preparation, JoinerProfile profile)
            {
                Attempt = attempt;
                Preparation = preparation;
                InitialProfile = profile;
                Profile = profile;
            }
        }

        // Retained after cancellation so a completed/cancelled replacement still
        // invalidates cleanup captured by an older attempt.
        private object preparedCharacterLoadAttempt = new object();
        private PreparedRestoreContinuationBinding activeRestoreContinuation;
        internal object PreparedCharacterLoadAttempt => preparedCharacterLoadAttempt;

        // The exact committed head a received typed checkpoint was admitted
        // under, with that source record's own revision and digest. It is
        // content identity only: a commit binds it to the record it captured,
        // and a head is never inferred from a save hash, slot, seed or peer
        // claim. The head is cleared whenever the source capsule is replaced or
        // abandoned, so a later commit can never reuse it.
        private CampaignHeadReference activeVerifiedCampaignHead;
        private ulong activeVerifiedCharacterRevision;
        private byte[] activeVerifiedCharacterDigest;

        private void RememberVerifiedCampaignHead(CampaignHeadReference head,
            ulong characterRevision, byte[] characterDigest)
        {
            if (head == null || characterRevision == 0UL ||
                characterDigest == null || characterDigest.Length != 32)
            {
                ClearVerifiedCampaignHead();
                return;
            }
            activeVerifiedCampaignHead = head;
            activeVerifiedCharacterRevision = characterRevision;
            activeVerifiedCharacterDigest = (byte[])characterDigest.Clone();
        }

        private void ClearVerifiedCampaignHead()
        {
            activeVerifiedCampaignHead = null;
            activeVerifiedCharacterRevision = 0UL;
            activeVerifiedCharacterDigest = null;
        }

        private bool TryGetVerifiedCampaignHead(out CampaignHeadReference head,
            out ulong characterRevision, out byte[] characterDigest)
        {
            head = activeVerifiedCampaignHead;
            characterRevision = activeVerifiedCharacterRevision;
            characterDigest = activeVerifiedCharacterDigest == null
                ? null
                : (byte[])activeVerifiedCharacterDigest.Clone();
            return head != null && characterRevision != 0UL &&
                characterDigest != null && characterDigest.Length == 32;
        }

        private static bool TryCreateCampaignHead(CampaignRevisionReference reference,
            out CampaignHeadReference head)
        {
            head = null;
            return reference != null &&
                CampaignHeadReference.TryCreate(reference.CampaignId,
                    reference.Revision, reference.GetManifestHash(),
                    out head, out _) && head != null;
        }

        private static bool TryDescribeVerifiedSource(
            FrozenCampaignCharacterCapsule source, out ulong characterRevision,
            out byte[] characterDigest)
        {
            characterRevision = 0UL;
            characterDigest = null;
            if (source == null || source.OwnerSteamId == 0UL ||
                source.CharacterRevision == 0UL)
                return false;
            byte[] bytes = source.GetEncodedBytes();
            if (bytes == null || bytes.Length == 0) return false;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                characterDigest = sha.ComputeHash(bytes);
            if (characterDigest == null || characterDigest.Length != 32)
                return false;
            characterRevision = source.CharacterRevision;
            return true;
        }

        /// <summary>
        /// Declared here because every reduced test project links this partial;
        /// the shipped manager implements it beside the profile claim writer.
        /// With no implementation the call is removed and the record stays
        /// lineage-free, exactly as when no verified head is available.
        /// </summary>
        partial void BindCapturedProfileClaim(JoinerProfile profile,
            SteamIdCharacterHandle handle, Func<bool> isCurrent, ref bool refused);

        private void BeginPreparedCharacterLoadAttempt()
        {
            MixedCharacterLiveCustody.RetirePending(null);
            preparedCharacterLoadAttempt = new object();
            activeRestoreContinuation = null;
            activeSourceCapsuleCustody = null;
            ClearVerifiedCampaignHead();
        }

        /// <summary>
        /// Rejects only the entry attempt, until an explicit prepare or stable
        /// main-menu teardown. Generic transfer cancellation does not latch.
        /// </summary>
        public void RejectPreparedCharacterLoad(string reason, Func<bool> isCurrent = null)
        {
            object attempt = preparedCharacterLoadAttempt;
            ulong session = SteamIdCharacterResolver.SessionGeneration;
            CharacterHandleContinuation preparation = pendingCharacterContinuation;
            bool Current() => ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                session == SteamIdCharacterResolver.SessionGeneration &&
                (isCurrent == null || isCurrent());
            if (!Current()) return;
            rejectedPreparedLoad = true;
            TryLiveRestoreFailureStep("close personal trades", () => PlayerTradeManager.Instance?.Shutdown());
            if (!Current()) return;
            SteamIdCharacterResolver.EndSession();
            if (!Current()) return;
            CancelPreparedCharacterLoad(reason, preparation);
        }
        private bool TryStopPreviousCharacterRestore(out string error)
        {
            error = string.Empty;
            CharacterHandleContinuation previousPreparation = pendingCharacterContinuation;
            object previousAttempt = preparedCharacterLoadAttempt;
            bool OwnsStop() => ReferenceEquals(previousAttempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(previousPreparation, pendingCharacterContinuation);
            Coroutine previous = applyCoroutine;
            applyCoroutine = null;
            try
            {
                if (previous != null) StopCoroutine(previous);
            }
            catch (Exception ex)
            {
                if (OwnsStop())
                    rejectedPreparedLoad = true;
                error = "The previous personal character restore could not be stopped: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
            if (!OwnsStop())
            {
                error = "The character preparation was replaced while stopping its previous restore.";
                return false;
            }
            ClearInstalledCharacterTarget();
            return true;
        }

        private bool TryStartPreparedCharacterRestore(
            WorldGameObject playerBeforeLoad, CharacterHandleContinuation expectedPreparation,
            out string error)
        {
            error = string.Empty;
            object startAttempt = preparedCharacterLoadAttempt;
            bool OwnsStart() => ReferenceEquals(startAttempt, preparedCharacterLoadAttempt) &&
                OwnsPreparedContinuation(expectedPreparation);
            if (!OwnsStart())
            {
                error = "The character preparation was replaced before starting its restore.";
                return false;
            }
            var continuationBinding = new PreparedRestoreContinuationBinding(
                startAttempt, expectedPreparation, pendingLoadProfile);
            activeRestoreContinuation = continuationBinding;
            bool OwnsBoundStart() => OwnsStart() &&
                ReferenceEquals(activeRestoreContinuation, continuationBinding);
            Coroutine started;
            try
            {
                started = StartCoroutine(ApplyAfterFreshPlayerReady(
                    playerBeforeLoad, expectedPreparation, continuationBinding));
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(activeRestoreContinuation, continuationBinding))
                    activeRestoreContinuation = null;
                error = "The personal character restore could not be started: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
            // StartCoroutine executes the first MoveNext synchronously. Its
            // callbacks can prepare another load before it returns this handle.
            if (!OwnsBoundStart())
            {
                try { if (started != null) StopCoroutine(started); }
                catch (Exception) { /* The superseded marker never owns replacement state. */ }
                error = "The character preparation was replaced while starting its restore.";
                return false;
            }
            if (started == null)
            {
                if (ReferenceEquals(activeRestoreContinuation, continuationBinding))
                    activeRestoreContinuation = null;
                error = "Unity did not start the personal character restore.";
                return false;
            }
            applyCoroutine = started;
            return true;
        }

        private bool IsCleanForNativeTypedHostStartupPreparation(
            object expectedAttempt)
        {
            return expectedAttempt != null &&
                ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt) &&
                pendingCharacterContinuation == null && pendingCharacterHandle == null &&
                pendingLoadProfile == null && activeRestoreContinuation == null &&
                applyCoroutine == null && activeSourceCapsuleCustody == null &&
                !pendingProfileInstalledBeforeSpawn && !nativeNewGameCharacterArmed &&
                !appliedThisSession && !rejectedPreparedLoad &&
                installedCharacterPreparation == null &&
                installedCharacterAttempt == null && installedCharacterGame == null &&
                installedCharacterSave == null && installedCharacterItem == null &&
                installedCharacterParameters == null &&
                MixedCharacterLiveCustody.IsClearForNativeHostPreparation;
        }

        /// <summary>
        /// Establishes the host's initial own-character restore continuation
        /// for the exact typed existing-save startup that is about to enter
        /// CharacterLoad. This is deliberately not the client profile-prepare
        /// route and never replaces any incumbent profile, continuation,
        /// coroutine, installed target, or mixed-stat custody.
        /// </summary>
        private bool TryBeginNativeTypedHostStartupPreparation(
            object expectedAttempt, MainGame expectedGame, GameSave expectedSave,
            SaveSlotData expectedSlot, object expectedWorldRoot,
            SteamLobbyManager expectedLobby, OnlineCoopManager expectedOnline,
            SteamP2PManager expectedTransport, GameLoadSync expectedLoadSync,
            object expectedWorldEntryCycle,
            ActorOperationSessionBinding expectedActorSession,
            WorldEntryLoadAttempt expectedWorldEntryAttempt,
            TypedCheckpointCustody expectedHead, object expectedWorldCustody,
            WorldGenerationNativeRoots expectedWorldRoots,
            ulong expectedLobbyId,
            SteamIdCharacterHandle exactHandle,
            CharacterHandleContinuation exactPreparation,
            ulong expectedLocalActor, ulong expectedCharacterSession,
            out object createdAttempt, out string error)
        {
            createdAttempt = null;
            error = "The typed host character preparation was superseded.";
            if (!IsCleanForNativeTypedHostStartupPreparation(expectedAttempt) ||
                expectedGame == null || expectedSave == null || expectedSlot == null ||
                expectedWorldRoot == null || expectedLobby == null ||
                expectedOnline == null || expectedTransport == null ||
                expectedLoadSync == null || expectedWorldEntryCycle == null ||
                expectedActorSession == null || expectedWorldEntryAttempt == null ||
                expectedHead == null || expectedWorldCustody == null ||
                expectedWorldRoots == null || exactHandle == null ||
                exactPreparation == null || expectedLocalActor == 0UL ||
                exactHandle.SteamId != expectedLocalActor ||
                expectedCharacterSession == 0UL ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(exactHandle,
                    exactPreparation, expectedCharacterSession) ||
                !IsNativeTypedHostStartupSourceCurrent(expectedGame, expectedSave,
                    expectedSlot, expectedWorldRoot, expectedLobby, expectedOnline,
                    expectedTransport, expectedLoadSync, expectedWorldEntryCycle,
                    expectedActorSession, expectedWorldEntryAttempt, expectedHead,
                    expectedWorldCustody, expectedWorldRoots, expectedLobbyId,
                    expectedLocalActor,
                    expectedCharacterSession) ||
                // The source/lobby/custody queries above may invoke Steam or
                // native callbacks. Recheck only passive owner identities and
                // manager cleanliness after those callbacks, immediately
                // before publishing this attempt's preparation fields.
                !IsNativeTypedHostStartupPreparationSnapshotCurrent(
                    expectedAttempt, expectedGame, expectedSave, expectedSlot,
                    expectedWorldRoot, expectedLobby, expectedOnline,
                    expectedTransport, expectedLoadSync,
                    expectedWorldEntryCycle, expectedActorSession,
                    expectedWorldEntryAttempt, expectedHead,
                    expectedWorldCustody, expectedWorldRoots, expectedLobbyId,
                    expectedLocalActor, expectedCharacterSession, exactHandle,
                    exactPreparation))
                return false;

            object attempt = new object();
            // Publish ownership to the caller before StartCoroutine or any
            // subsequent callback-capable check. The outer capture transaction
            // can then roll back this exact attempt if a callback throws.
            createdAttempt = attempt;
            pendingCharacterHandle = exactHandle;
            pendingCharacterContinuation = exactPreparation;
            preparedCharacterLoadAttempt = attempt;
            pendingLoadProfile = null;
            activeRestoreContinuation = null;
            activeSourceCapsuleCustody = null;
            ClearVerifiedCampaignHead();
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = false;
            appliedThisSession = false;
            activeSaveHash = string.Empty;
            activeWorldSeed = expectedSave.dungeon_seed;
            storedIdentificationColor = null;

            if (!TryStartPreparedCharacterRestore(expectedGame.player,
                    exactPreparation, out error))
            {
                TryRollbackNativeTypedHostStartupPreparation(attempt,
                    exactPreparation, exactHandle);
                return false;
            }

            if (!ReferenceEquals(preparedCharacterLoadAttempt, attempt) ||
                !ReferenceEquals(pendingCharacterContinuation, exactPreparation) ||
                !ReferenceEquals(pendingCharacterHandle, exactHandle) ||
                !ReferenceEquals(pendingLoadProfile, null) ||
                !ReferenceEquals(activeRestoreContinuation?.Attempt, attempt) ||
                !ReferenceEquals(activeRestoreContinuation?.Preparation,
                    exactPreparation) ||
                !ReferenceEquals(activeRestoreContinuation?.InitialProfile, null) ||
                activeRestoreContinuation?.TypedProfilePromoted == true ||
                applyCoroutine == null ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(exactHandle,
                    exactPreparation, expectedCharacterSession) ||
                !IsNativeTypedHostStartupSourceCurrent(expectedGame, expectedSave,
                    expectedSlot, expectedWorldRoot, expectedLobby, expectedOnline,
                    expectedTransport, expectedLoadSync, expectedWorldEntryCycle,
                    expectedActorSession, expectedWorldEntryAttempt, expectedHead,
                    expectedWorldCustody, expectedWorldRoots, expectedLobbyId,
                    expectedLocalActor,
                    expectedCharacterSession))
            {
                error = "The typed host character preparation changed during its restore-coroutine start.";
                TryRollbackNativeTypedHostStartupPreparation(attempt,
                    exactPreparation, exactHandle);
                return false;
            }

            createdAttempt = attempt;
            error = string.Empty;
            return true;
        }

        private bool IsNativeTypedHostStartupPreparationSnapshotCurrent(
            object expectedAttempt, MainGame expectedGame, GameSave expectedSave,
            SaveSlotData expectedSlot, object expectedWorldRoot,
            SteamLobbyManager expectedLobby, OnlineCoopManager expectedOnline,
            SteamP2PManager expectedTransport, GameLoadSync expectedLoadSync,
            object expectedWorldEntryCycle,
            ActorOperationSessionBinding expectedActorSession,
            WorldEntryLoadAttempt expectedWorldEntryAttempt,
            TypedCheckpointCustody expectedHead, object expectedWorldCustody,
            WorldGenerationNativeRoots expectedWorldRoots, ulong expectedLobbyId,
            ulong expectedLocalActor, ulong expectedCharacterSession,
            SteamIdCharacterHandle expectedHandle,
            CharacterHandleContinuation expectedPreparation)
        {
            return IsCleanForNativeTypedHostStartupPreparation(expectedAttempt) &&
                ReferenceEquals(MainGame.me, expectedGame) &&
                ReferenceEquals(expectedGame?.save, expectedSave) &&
                ReferenceEquals(expectedGame?.save_slot, expectedSlot) &&
                ReferenceEquals(expectedGame?.world_root, expectedWorldRoot) &&
                ReferenceEquals(expectedSlot?.linked_save, expectedSave) &&
                ReferenceEquals(SteamLobbyManager.Instance, expectedLobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, expectedOnline) &&
                ReferenceEquals(SteamP2PManager.Instance, expectedTransport) &&
                ReferenceEquals(GameLoadSync.Instance, expectedLoadSync) &&
                ReferenceEquals(expectedLoadSync?.CurrentWorldEntryCycle,
                    expectedWorldEntryCycle) &&
                ReferenceEquals(expectedLoadSync?.CurrentWorldEntryAttempt,
                    expectedWorldEntryAttempt) &&
                ReferenceEquals(expectedTransport?.WorldEntryAdmissionSession,
                    expectedActorSession) &&
                ReferenceEquals(expectedTransport?.ActiveWorldEntryAttempt,
                    expectedWorldEntryAttempt) &&
                expectedActorSession?.Role == ActorOperationSessionRole.Host &&
                expectedActorSession.LocalActorSteamId == expectedLocalActor &&
                expectedActorSession.HostSteamId == expectedLocalActor &&
                expectedActorSession.LobbyId == expectedLobbyId &&
                expectedWorldEntryAttempt != null &&
                !expectedWorldEntryAttempt.IsNewGame &&
                expectedWorldEntryAttempt.LobbyId == expectedLobbyId &&
                expectedWorldEntryAttempt.HostSteamId == expectedLocalActor &&
                expectedWorldEntryAttempt.Contains(expectedLocalActor) &&
                expectedLobby?.IsInLobby == true && expectedLobby.IsHost &&
                expectedLobby.CurrentLobbyID.m_SteamID == expectedLobbyId &&
                expectedOnline != null && !expectedOnline.IsOnlineCoopEnabled &&
                !expectedOnline.IsHost && expectedOnline.LocalPlayerComponent == null &&
                !MainGame.game_started &&
                ReferenceEquals(expectedHead?.DecodedSave, expectedSave) &&
                !expectedHead.IsReceivedEntrySource &&
                expectedHead.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator
                    .IsActiveTypedStartupCustodyIdentityCurrent(
                        expectedWorldCustody, expectedSave, expectedHead,
                        expectedWorldRoots) &&
                expectedWorldRoots?.IsCurrent() == true &&
                SteamIdCharacterResolver.IsPassivelyCurrent(expectedHandle,
                    expectedPreparation, expectedCharacterSession);
        }

        private static bool IsNativeTypedHostStartupSourceCurrent(
            MainGame game, GameSave save, SaveSlotData slot, object worldRoot,
            SteamLobbyManager lobby, OnlineCoopManager online,
            SteamP2PManager transport, GameLoadSync loadSync, object cycle,
            ActorOperationSessionBinding actorSession,
            WorldEntryLoadAttempt attempt, TypedCheckpointCustody head,
            object activeWorldCustody, WorldGenerationNativeRoots worldRoots,
            ulong lobbyId, ulong actorSteamId, ulong characterSession)
        {
            return ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game?.save, save) &&
                ReferenceEquals(game?.save_slot, slot) &&
                ReferenceEquals(game?.world_root, worldRoot) &&
                ReferenceEquals(slot?.linked_save, save) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(loadSync?.CurrentWorldEntryCycle, cycle) &&
                ReferenceEquals(loadSync?.CurrentWorldEntryAttempt, attempt) &&
                ReferenceEquals(transport?.WorldEntryAdmissionSession,
                    actorSession) &&
                ReferenceEquals(transport?.ActiveWorldEntryAttempt, attempt) &&
                transport.IsCurrentWorldEntryAttempt(attempt) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession,
                    actorSession) &&
                actorSession?.Role == ActorOperationSessionRole.Host &&
                actorSession.LocalActorSteamId == actorSteamId &&
                actorSession.HostSteamId == actorSteamId &&
                attempt != null && !attempt.IsNewGame &&
                attempt.MatchesSession(actorSession) &&
                lobby?.IsInLobby == true && lobby.IsHost &&
                lobby.CurrentLobbyID.m_SteamID == lobbyId && lobbyId != 0UL &&
                online != null && !online.IsOnlineCoopEnabled && !online.IsHost &&
                online.LocalPlayerComponent == null &&
                !MainGame.game_started &&
                LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(
                    save) &&
                ReferenceEquals(head?.DecodedSave, save) &&
                !head.IsReceivedEntrySource && head.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, save, head) &&
                worldRoots?.IsCurrent() == true &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration == characterSession;
        }

        private bool TryRollbackNativeTypedHostStartupPreparation(
            object expectedAttempt,
            CharacterHandleContinuation expectedPreparation,
            SteamIdCharacterHandle expectedHandle)
        {
            if (expectedAttempt == null || expectedPreparation == null ||
                expectedHandle == null ||
                !ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt) ||
                !ReferenceEquals(pendingCharacterContinuation,
                    expectedPreparation) ||
                !ReferenceEquals(pendingCharacterHandle, expectedHandle) ||
                pendingLoadProfile != null || pendingProfileInstalledBeforeSpawn ||
                activeSourceCapsuleCustody != null ||
                !ReferenceEquals(installedCharacterPreparation, null) ||
                !ReferenceEquals(installedCharacterAttempt, null) ||
                !ReferenceEquals(installedCharacterGame, null) ||
                !ReferenceEquals(installedCharacterSave, null) ||
                !ReferenceEquals(installedCharacterItem, null) ||
                !ReferenceEquals(installedCharacterParameters, null) ||
                HasCurrentNativeTypedHostStartupEntryFor(expectedAttempt,
                    expectedPreparation, expectedHandle))
                return false;

            Coroutine ownedCoroutine = applyCoroutine;
            try
            {
                if (ownedCoroutine != null) StopCoroutine(ownedCoroutine);
            }
            catch (Exception)
            {
                // The attempt is still revoked below. A callback from an
                // unsuccessful Unity stop can no longer pass its ownership
                // checks and must not be allowed to retain this continuation.
            }

            if (HasCurrentNativeTypedHostStartupEntryFor(expectedAttempt,
                    expectedPreparation, expectedHandle))
            {
                // StopCoroutine can synchronously reenter and admit a new
                // original StartPlayingGame call against this same exact host
                // preparation. Its entry now owns these shared roots. Unity
                // may have disposed the coroutine while returning from the
                // callback, so restore the exact continuation only if that
                // successor still owns the unchanged, pre-install state.
                if (applyCoroutine == null &&
                    ReferenceEquals(preparedCharacterLoadAttempt,
                        expectedAttempt) &&
                    ReferenceEquals(pendingCharacterContinuation,
                        expectedPreparation) &&
                    ReferenceEquals(pendingCharacterHandle, expectedHandle) &&
                    pendingLoadProfile == null &&
                    !pendingProfileInstalledBeforeSpawn &&
                    activeSourceCapsuleCustody == null &&
                    !rejectedPreparedLoad)
                {
                    try
                    {
                        TryStartPreparedCharacterRestore(
                            MainGame.me?.player, expectedPreparation, out _);
                    }
                    catch (Exception)
                    {
                        // Preserve the successor's admission and preparation
                        // even when Unity refuses to restore its coroutine.
                    }
                }
                return false;
            }

            if (!ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt) ||
                !ReferenceEquals(pendingCharacterContinuation,
                    expectedPreparation) ||
                !ReferenceEquals(pendingCharacterHandle, expectedHandle) ||
                pendingLoadProfile != null || pendingProfileInstalledBeforeSpawn ||
                activeSourceCapsuleCustody != null ||
                HasCurrentNativeTypedHostStartupEntryFor(expectedAttempt,
                    expectedPreparation, expectedHandle) ||
                (activeRestoreContinuation != null &&
                 (!ReferenceEquals(activeRestoreContinuation.Attempt,
                     expectedAttempt) ||
                  !ReferenceEquals(activeRestoreContinuation.Preparation,
                     expectedPreparation))))
                return false;

            applyCoroutine = null;
            activeRestoreContinuation = null;
            pendingCharacterContinuation = null;
            pendingCharacterHandle = null;
            pendingLoadProfile = null;
            activeSourceCapsuleCustody = null;
            ClearVerifiedCampaignHead();
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = false;
            appliedThisSession = false;
            activeSaveHash = string.Empty;
            activeWorldSeed = -1;
            preparedCharacterLoadAttempt = new object();
            return true;
        }

        public void CancelPreparedCharacterLoad(
            string reason,
            CharacterHandleContinuation expectedPreparation = null)
        {
            CancelPreparedCharacterLoadCore(reason, expectedPreparation, null);
        }

        internal object PendingCharacterLoadPreparation =>
            pendingCharacterContinuation;

        /// <summary>
        /// Narrow object-typed adapter for owners that capture profile state
        /// without granting access to the continuation's implementation type.
        /// It still reaches the expected-preparation/attempt cancellation gate.
        /// </summary>
        internal void CancelPreparedCharacterLoad(string reason,
            object expectedPreparation, object expectedAttempt)
        {
            TryCancelPreparedCharacterLoad(reason, expectedPreparation,
                expectedAttempt);
        }

        internal bool TryCancelPreparedCharacterLoad(string reason,
            object expectedPreparation, object expectedAttempt)
        {
            CharacterHandleContinuation preparation =
                expectedPreparation as CharacterHandleContinuation;
            if (expectedPreparation != null && preparation == null) return false;
            return CancelPreparedCharacterLoadCore(reason, preparation,
                expectedAttempt);
        }

        /// <summary>
        /// Cancels only the exact preparation and enclosing profile attempt captured
        /// by one received-save handoff. The extra identity prevents an old callback
        /// from cancelling a replacement that reused the same character continuation.
        /// </summary>
        internal void CancelPreparedCharacterLoad(
            string reason,
            CharacterHandleContinuation expectedPreparation,
            object expectedAttempt)
        {
            CancelPreparedCharacterLoadCore(reason, expectedPreparation, expectedAttempt);
        }

        internal bool OwnsPreparedCharacterLoad(
            CharacterHandleContinuation expectedPreparation,
            object expectedAttempt)
        {
            return expectedPreparation != null && expectedAttempt != null &&
                ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt) &&
                OwnsPreparedContinuation(expectedPreparation);
        }

        private bool CancelPreparedCharacterLoadCore(
            string reason,
            CharacterHandleContinuation expectedPreparation,
            object expectedAttempt)
        {
            if ((expectedAttempt != null &&
                 !ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt)) ||
                (expectedPreparation != null &&
                !ReferenceEquals(pendingCharacterContinuation, expectedPreparation))
               )
                return false;
            object clearingAttempt = preparedCharacterLoadAttempt;
            CharacterHandleContinuation clearingPreparation = pendingCharacterContinuation;
            Coroutine pendingCoroutine = applyCoroutine;
            applyCoroutine = null;
            try
            {
                if (pendingCoroutine != null)
                    StopCoroutine(pendingCoroutine);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[JoinerProfile] Could not stop the pending character " +
                    "apply coroutine: " + ex.Message);
            }

            if (!ReferenceEquals(preparedCharacterLoadAttempt, clearingAttempt) ||
                (expectedAttempt != null &&
                 !ReferenceEquals(preparedCharacterLoadAttempt, expectedAttempt)) ||
                !ReferenceEquals(pendingCharacterContinuation, clearingPreparation) ||
                (expectedPreparation != null &&
                 !ReferenceEquals(pendingCharacterContinuation, expectedPreparation)))
                return false;
            bool cleared = ClearPreparedCharacterSessionState(clearingPreparation);
            if (!cleared) return false;
            CoopMod.Logger.LogWarning(
                $"[JoinerProfile] Cancelled prepared character load: " +
                $"{(string.IsNullOrEmpty(reason) ? "unspecified" : reason)}");
            return ReferenceEquals(preparedCharacterLoadAttempt, clearingAttempt) &&
                pendingCharacterContinuation == null;
        }


        private bool TryResumePreparedCharacter(
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (pendingCharacterHandle == null ||
                pendingCharacterContinuation == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    pendingCharacterContinuation,
                    out handle,
                    out failure))
            {
                return false;
            }
            if (!object.ReferenceEquals(handle, pendingCharacterHandle))
            {
                handle = null;
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            return true;
        }
        // A Steam-ID admission can contain multiple load attempts. Keep the
        // exact preparation and native roots installed by this attempt; a
        // repeated pre-spawn call must not bless a replacement save or item.
        private CharacterHandleContinuation installedCharacterPreparation;
        private object installedCharacterAttempt;
        private MainGame installedCharacterGame;
        private GameSave installedCharacterSave;
        private Item installedCharacterItem;
        private GameRes installedCharacterParameters;

        private void ClearInstalledCharacterTarget()
        {
            installedCharacterPreparation = null;
            installedCharacterAttempt = null;
            installedCharacterGame = null;
            installedCharacterSave = null;
            installedCharacterItem = null;
            installedCharacterParameters = null;
        }

        /// <summary>
        /// Called synchronously from StartPlayingGame before vanilla passes the
        /// downloaded player Item to SpawnPlayer.
        /// </summary>
        public bool InstallPreparedCharacterBeforeSpawn(out string error)
        {
            try { return InstallPreparedCharacterBeforeSpawnCore(out error); }
            catch (Exception ex)
            {
                error = "The prepared character installation failed: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
        }

        partial void AdmitReleasedNativeBootstrapHostLoad(MainGame game, GameSave save,
            ref bool admitted);

        partial void CheckReleasedNativeBootstrapHostLoad(MainGame game, GameSave save,
            ref bool current);

        partial void BindReleasedNativeBootstrapHostCharacterInstall(
            MainGame game, GameSave save, Item installedItem,
            GameRes installedParameters, Func<bool> isCurrent,
            ref bool admitted);

        private bool InstallPreparedCharacterBeforeSpawnCore(out string error)
        {
            error = string.Empty;
            if (rejectedPreparedLoad)
            {
                error =
                    "The multiplayer session ended before character restoration completed.";
                return false;
            }

            CharacterHandleContinuation preparation = pendingCharacterContinuation;
            JoinerProfile profile = pendingLoadProfile;
            // Pin the invocation before external lobby/identity reads, not
            // after a callback could have replaced the load under this caller.
            object attempt = preparedCharacterLoadAttempt;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            bool typedCheckpointRequired =
                LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(save);
            bool receivedTypedCheckpoint = false;
            TypedCheckpointCustody typedCheckpoint = null;
            object activeTypedWorldCustody = null;
            bool hasPreparedJoinerState =
                pendingLoadProfile != null ||
                nativeNewGameCharacterArmed ||
                pendingProfileInstalledBeforeSpawn ||
                (typedCheckpointRequired && preparation != null &&
                 pendingCharacterHandle != null);
            if (typedCheckpointRequired &&
                !hasPreparedJoinerState &&
                (pendingCharacterContinuation == null || pendingCharacterHandle == null))
            {
                error = "The selected typed checkpoint has no exact prepared Steam-ID install owner.";
                return false;
            }
            if (typedCheckpointRequired && !pendingProfileInstalledBeforeSpawn &&
                nativeNewGameCharacterArmed)
            {
                error = "A selected typed checkpoint cannot use the native fresh-character route.";
                return false;
            }
            if (typedCheckpointRequired &&
                (!LocalHostNativeReadCoordinator.TryGetActiveTypedCheckpoint(
                    save, out typedCheckpoint, out activeTypedWorldCustody) ||
                 typedCheckpoint == null || activeTypedWorldCustody == null))
            {
                error = "The selected typed checkpoint lost its exact active-world custody before character spawn.";
                return false;
            }
            receivedTypedCheckpoint = typedCheckpoint?.IsReceivedEntrySource == true;
            SteamP2PManager receivedCheckpointTransport = receivedTypedCheckpoint
                ? SteamP2PManager.Instance : null;
            ActorOperationSessionBinding receivedCheckpointSession =
                receivedCheckpointTransport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt receivedCheckpointAttempt =
                receivedCheckpointTransport?.ActiveWorldEntryAttempt;
            ulong receivedCharacterSessionGeneration = receivedTypedCheckpoint
                ? SteamIdCharacterResolver.SessionGeneration : 0UL;
            if (receivedTypedCheckpoint &&
                (!SaveTransferManager.IsReceivedNativeEntryCurrentForExactSave(save) ||
                 receivedCheckpointTransport == null ||
                 receivedCheckpointSession == null ||
                 receivedCheckpointAttempt == null ||
                 receivedCharacterSessionGeneration == 0UL))
            {
                error = "The selected received checkpoint attempt changed before own-character installation.";
                return false;
            }
            bool ReceivedInstallAttemptCurrent() => !receivedTypedCheckpoint ||
                SaveTransferManager.IsReceivedNativeEntryCurrentForExactSave(save);
            bool TypedSourceCurrent() => typedCheckpointRequired &&
                typedCheckpoint != null && ReceivedInstallAttemptCurrent() &&
                typedCheckpoint.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeTypedWorldCustody, save, typedCheckpoint);
            bool onlineLoad = SteamLobbyManager.Instance?.IsInLobby == true ||
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            // The released native new-game host is the explicit fresh-character
            // admission for its own exact released world; builds without the
            // release partial keep refusing.
            bool releasedBootstrapHost = false;
            if (!hasPreparedJoinerState && !typedCheckpointRequired && onlineLoad &&
                !IsJoinerLoadContext())
                AdmitReleasedNativeBootstrapHostLoad(game, save, ref releasedBootstrapHost);
            if (!hasPreparedJoinerState && !typedCheckpointRequired && onlineLoad &&
                !releasedBootstrapHost)
            {
                error = "An online character load has no typed selection or explicit fresh-character admission.";
                return false;
            }
            if (!hasPreparedJoinerState && !IsJoinerLoadContext())
            {
                MainGame trustedGame = game;
                GameSave trustedSave = save;
                Item trustedItem = null;
                GameRes trustedParameters = null;
                bool trustedInventoryResolved = false;
                object trustedAttempt = attempt;
                ulong trustedSession = SteamIdCharacterResolver.SessionGeneration;
                bool ReleasedHostLoadCurrent()
                {
                    if (!releasedBootstrapHost) return true;
                    bool current = false;
                    CheckReleasedNativeBootstrapHostLoad(trustedGame, trustedSave, ref current);
                    return current;
                }
                bool TrustedTargetCurrent() => trustedSave != null && ReleasedHostLoadCurrent() &&
                    ReferenceEquals(trustedGame, MainGame.me) &&
                    ReferenceEquals(trustedAttempt, preparedCharacterLoadAttempt) &&
                    trustedSession == SteamIdCharacterResolver.SessionGeneration &&
                    ReferenceEquals(MainGame.me?.save, trustedSave) &&
                    ReferenceEquals(pendingCharacterContinuation, preparation) &&
                    ReferenceEquals(pendingLoadProfile, profile) &&
                    !rejectedPreparedLoad && !IsJoinerLoadContext() &&
                    (!trustedInventoryResolved ||
                        (ReferenceEquals(trustedItem, trustedSave.GetSavedPlayerInventory()) &&
                         ReferenceEquals(trustedParameters, trustedItem?.GetParams()))) &&
                    ReferenceEquals(trustedGame, MainGame.me) &&
                    ReferenceEquals(MainGame.me?.save, trustedSave) &&
                    ReferenceEquals(pendingCharacterContinuation, preparation) &&
                    ReferenceEquals(trustedAttempt, preparedCharacterLoadAttempt) &&
                    trustedSession == SteamIdCharacterResolver.SessionGeneration;
                if (!TrustedTargetCurrent())
                {
                    error = "The trusted character load was replaced before installation.";
                    return false;
                }
                trustedItem = trustedSave.GetSavedPlayerInventory();
                trustedParameters = trustedItem?.GetParams();
                trustedInventoryResolved = true;
                if (!TrustedTargetCurrent())
                {
                    error = "The trusted character load was replaced while resolving its inventory.";
                    return false;
                }
                if (SteamLobbyManager.Instance?.IsInLobby == true ||
                    OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
                {
                    if (!EnsureRecordManifestCoverage() ||
                        !EnsurePlayerRootManifestCoverage(
                            trustedItem, trustedSave))
                    {
                        error = "The online character target contains unclassified native fields.";
                        return false;
                    }
                }
                if (!TrustedTargetCurrent()) return false;
                CosmeticsSync cosmetics = CosmeticsSync.Instance;
                if (cosmetics == null || !cosmetics.RestoreLocalDefaultForTrustedLoad())
                {
                    error = "The local appearance default could not be restored for this load.";
                    return false;
                }
                if (!TrustedTargetCurrent())
                {
                    error = "The trusted character load was replaced during appearance restoration.";
                    return false;
                }
                LocalConfigurationGameResStore.SeedOrApplyTrustedLocalSave(
                    trustedParameters, TrustedTargetCurrent);
                if (TrustedTargetCurrent())
                {
                    if (!releasedBootstrapHost) return true;

                    // The released host's one-shot character admission is
                    // bound to this exact successfully installed saved Item.
                    // The released owner retains it for the later native
                    // Intro completion fence; the claim flag alone does not
                    // certify that installation succeeded.
                    bool freshInstallAdmitted = false;
                    BindReleasedNativeBootstrapHostCharacterInstall(
                        trustedGame, trustedSave, trustedItem,
                        trustedParameters, TrustedTargetCurrent,
                        ref freshInstallAdmitted);
                    if (freshInstallAdmitted && TrustedTargetCurrent())
                        return true;
                }
                error = "The trusted character load was replaced during local settings restoration.";
                return false;
            }
            bool typedHostInstall = typedCheckpointRequired &&
                IsAuthenticatedTypedHostInstallContext(
                    typedCheckpoint, activeTypedWorldCustody, save,
                    pendingCharacterHandle);
            if (hasPreparedJoinerState && !IsJoinerLoadContext() &&
                !typedHostInstall)
            {
                error = "The multiplayer lobby ended before character installation.";
                return false;
            }

            if (IsJoinerLoadContext() && !typedCheckpointRequired &&
                pendingLoadProfile != null)
            {
                error = "The online save has no admitted typed checkpoint or explicit legacy migration proof.";
                return false;
            }

            if (!EnsureRecordManifestCoverage())
            {
                error = "The character installation manifest does not cover the native records.";
                return false;
            }

            SteamIdCharacterHandle characterHandle = null;
            CharacterHandleFailure characterFailure =
                CharacterHandleFailure.None;
            if (hasPreparedJoinerState &&
                !TryResumePreparedCharacter(
                    out characterHandle,
                    out characterFailure))
            {
                error =
                    "The prepared Steam-ID character is no longer admitted (" +
                    characterFailure + ").";
                return false;
            }

            TypedCheckpointCharacter typedCharacter = null;
            JoinerProfile typedSelectedProfile = null;
            if (typedCheckpointRequired && !pendingProfileInstalledBeforeSpawn)
            {
                if (characterHandle == null ||
                    !typedCheckpoint.TryGetCharacter(characterHandle.SteamId,
                        out typedCharacter) || typedCharacter == null ||
                    typedCharacter.Descriptor.SteamId != characterHandle.SteamId ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        typedCharacter.Frame.EncodingVersion) ||
                    !typedCharacter.HasExactFormat18Body)
                {
                    error = "The selected checkpoint has no exact format-18 capsule for the local Steam-ID owner.";
                    return false;
                }

                byte[] selectedCapsule = typedCharacter.GetEncodedBytes();
                if (!JoinerProfile.TryDeserializeCheckpointCharacter(
                        selectedCapsule, characterHandle.SteamId, TypedSourceCurrent,
                        out JoinerProfile selectedProfile,
                        out CampaignCharacterRecordFailure selectedFailure) ||
                    selectedProfile == null ||
                    selectedProfile.SourceCapsuleCustody == null ||
                    selectedProfile.CapsuleCharacterSteamId != characterHandle.SteamId ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        selectedProfile.SourceCapsuleCustody.EncodingVersion) ||
                    !TypedCheckpointBytesEqual(selectedProfile.SourceCapsuleCustody.GetEncodedBytes(),
                        selectedCapsule) ||
                    !selectedProfile.IsBoundToCharacter(characterHandle) ||
                    !TypedSourceCurrent())
                {
                    error = "The exact selected checkpoint capsule could not be prepared for the local actor" +
                        (selectedFailure == CampaignCharacterRecordFailure.None
                            ? "."
                            : " (" + selectedFailure + ").");
                    return false;
                }

                JoinerProfile priorProfile = profile;
                if (!ReferenceEquals(pendingLoadProfile, priorProfile) ||
                    !TypedSourceCurrent())
                {
                    error = "The typed checkpoint or pending profile changed before installation preparation.";
                    return false;
                }
                if (!TryPromoteTypedProfileToRestoreContinuation(
                        attempt, preparation, priorProfile, selectedProfile,
                        out error))
                    return false;
                profile = selectedProfile;
                typedSelectedProfile = selectedProfile;
                activeSourceCapsuleCustody = selectedProfile.SourceCapsuleCustody;
                if (TryCreateCampaignHead(typedCheckpoint.SelectedReference,
                        out CampaignHeadReference typedHead) &&
                    TryDescribeVerifiedSource(selectedProfile.SourceCapsuleCustody,
                        out ulong typedRevision, out byte[] typedDigest))
                    RememberVerifiedCampaignHead(typedHead, typedRevision, typedDigest);
                else
                    ClearVerifiedCampaignHead();
                if (!TypedSourceCurrent() ||
                    !ReferenceEquals(pendingLoadProfile, selectedProfile))
                {
                    ClearVerifiedCampaignHead();
                    rejectedPreparedLoad = true;
                    error = "The selected checkpoint source changed while replacing the local profile draft.";
                    return false;
                }
            }
            else if (typedCheckpointRequired)
            {
                // Repeated StartPlayingGame prefixes are idempotent only for
                // the exact selected candidate. The selection is already
                // installed in pendingLoadProfile, so rebind the local gate to
                // that same object and recheck its retained capsule bytes.
                if (characterHandle == null || profile == null ||
                    !typedCheckpoint.TryGetCharacter(characterHandle.SteamId,
                        out typedCharacter) || typedCharacter == null ||
                    typedCharacter.Descriptor.SteamId != characterHandle.SteamId ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        typedCharacter.Frame.EncodingVersion) ||
                    !typedCharacter.HasExactFormat18Body ||
                    profile.SourceCapsuleCustody == null ||
                    profile.CapsuleCharacterSteamId != characterHandle.SteamId ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        profile.SourceCapsuleCustody.EncodingVersion) ||
                    !TypedCheckpointBytesEqual(
                        profile.SourceCapsuleCustody.GetEncodedBytes(),
                        typedCharacter.GetEncodedBytes()) ||
                    !ReferenceEquals(activeSourceCapsuleCustody,
                        profile.SourceCapsuleCustody) ||
                    !profile.IsBoundToCharacter(characterHandle) ||
                    !TypedSourceCurrent())
                {
                    error = "The installed typed profile no longer matches its exact selected checkpoint capsule.";
                    return false;
                }
                typedSelectedProfile = profile;
                if (TryCreateCampaignHead(typedCheckpoint.SelectedReference,
                        out CampaignHeadReference installedHead) &&
                    TryDescribeVerifiedSource(profile.SourceCapsuleCustody,
                        out ulong installedRevision, out byte[] installedDigest))
                    RememberVerifiedCampaignHead(installedHead, installedRevision,
                        installedDigest);
                else
                    ClearVerifiedCampaignHead();
            }

            Item target = null;
            GameRes targetParameters = null;
            string revision = activeSaveHash;
            int worldSeed = activeWorldSeed;
            bool ProfileBindingCurrent() => profile == null ||
                (typedCheckpointRequired
                    ? typedSelectedProfile != null &&
                      ReferenceEquals(profile, typedSelectedProfile) &&
                      profile.IsBoundToCharacter(characterHandle)
                    : profile.IsBoundToRevision(revision) &&
                      profile.IsBoundToCharacter(characterHandle));
            bool TypedWorldCurrent() => !typedCheckpointRequired ||
                typedCheckpoint != null && activeTypedWorldCustody != null &&
                typedCheckpoint.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeTypedWorldCustody, save, typedCheckpoint);
            CharacterProfileInstallContext installContext = null;
            bool RestoreTargetCurrent() =>
                ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(game, MainGame.me) && IsPreparedInstallTargetCurrent(
                preparation, profile, characterHandle, save, target,
                typedCheckpointRequired, typedCheckpoint, activeTypedWorldCustody) &&
                ReferenceEquals(attempt, preparedCharacterLoadAttempt) && ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(target.GetParams(), targetParameters) &&
                string.Equals(revision, activeSaveHash, StringComparison.Ordinal) &&
                worldSeed == activeWorldSeed && TypedWorldCurrent() &&
                ProfileBindingCurrent() &&
                (profile == null || save.dungeon_seed == worldSeed);
            bool Current() => RestoreTargetCurrent() && ReceivedInstallAttemptCurrent();
            bool PartyInstallationCurrent() => Current() &&
                receivedCheckpointTransport != null &&
                ReferenceEquals(SteamP2PManager.Instance, receivedCheckpointTransport) &&
                ReferenceEquals(receivedCheckpointTransport.WorldEntryAdmissionSession,
                    receivedCheckpointSession) &&
                ReferenceEquals(receivedCheckpointTransport.ActiveWorldEntryAttempt,
                    receivedCheckpointAttempt);
            bool PassivePartyInstallationCurrent() =>
                // The typed-world custody probe is callback-free in production;
                // run it before the passive profile/preparation checks so even a
                // reentrant boundary double cannot replace them after validation.
                TypedWorldCurrent() &&
                installContext?.IsCurrentAfterScopePassive == true &&
                ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(preparation, pendingCharacterContinuation) &&
                ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(save, game?.save) &&
                ReferenceEquals(installedCharacterPreparation, preparation) &&
                ReferenceEquals(installedCharacterAttempt, attempt) &&
                ReferenceEquals(installedCharacterGame, game) &&
                ReferenceEquals(installedCharacterSave, save) &&
                ReferenceEquals(installedCharacterItem, target) &&
                ReferenceEquals(installedCharacterParameters, targetParameters) &&
                ReferenceEquals(profile, pendingLoadProfile) &&
                ReferenceEquals(characterHandle, pendingCharacterHandle) &&
                !rejectedPreparedLoad &&
                string.Equals(revision, activeSaveHash, StringComparison.Ordinal) &&
                worldSeed == activeWorldSeed &&
                (profile == null || save.dungeon_seed == worldSeed) &&
                ProfileBindingCurrent() &&
                SteamIdCharacterResolver.IsPassivelyCurrent(characterHandle,
                    preparation, receivedCharacterSessionGeneration) &&
                ReferenceEquals(SteamP2PManager.Instance, receivedCheckpointTransport) &&
                ReferenceEquals(receivedCheckpointTransport?.WorldEntryAdmissionSession,
                    receivedCheckpointSession) &&
                ReferenceEquals(receivedCheckpointTransport?.ActiveWorldEntryAttempt,
                    receivedCheckpointAttempt) &&
                ReferenceEquals(StartupSavedInventoryField?.GetValue(save), target);

            // StartPlayingGame may query this boundary more than once. A
            // successful install remains valid only for the same captured
            // admission and is idempotent within that load.
            if (pendingProfileInstalledBeforeSpawn)
            {
                target = installedCharacterItem;
                targetParameters = installedCharacterParameters;
                if (ReferenceEquals(installedCharacterPreparation, preparation) &&
                    ReferenceEquals(installedCharacterAttempt, attempt) &&
                    ReferenceEquals(installedCharacterGame, game) &&
                    ReferenceEquals(installedCharacterSave, save) && Current())
                    return true;
                error = "The previously installed character target is no longer current.";
                return false;
            }

            if (nativeNewGameCharacterArmed && pendingLoadProfile == null)
            {
                if (!SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(
                        characterHandle,
                        out Item newPlayer,
                        out CharacterHandleFailure installFailure))
                {
                    error = "The fresh character install target is unavailable (" +
                        installFailure + ").";
                    return false;
                }

                if (!EnsurePlayerRootManifestCoverage(newPlayer, MainGame.me?.save))
                {
                    error = "The fresh character target contains unclassified native fields.";
                    return false;
                }
                target = newPlayer;
                targetParameters = newPlayer.GetParams();
                if (!Current())
                {
                    error = "The fresh character preparation was replaced before installation.";
                    return false;
                }
                if (!CharacterProfileInstallContext.TryCreate(
                        preparation, Current, Current,
                        out CharacterProfileInstallContext freshInstallContext,
                        out error))
                    return false;
                GameRes newPlayerParams = newPlayer.GetParams();
                if (!ApplyPreparedTransferReset(freshInstallContext,
                        newPlayerParams, newPlayer, save, Current, out error))
                    return false;
                if (!TryApplyPreparedLocalDeviceState(freshInstallContext,
                        newPlayerParams, newPlayer, save, Current, out error))
                {
                    return false;
                }
                if (!Current())
                {
                    error = "The fresh character preparation was replaced during local settings restoration.";
                    return false;
                }

                CosmeticsSync freshCosmetics = CosmeticsSync.Instance;
                if (freshCosmetics == null)
                {
                    error = "The local appearance manager is unavailable.";
                    return false;
                }
                if (!freshCosmetics.TryCaptureLocalDefaultCosmetics(
                        characterHandle, out CharacterCosmeticsState freshAppearance,
                        out error) || !Current() ||
                    !freshCosmetics.TryInstallCharacterCosmetics(
                        characterHandle, freshAppearance, out error) || !Current())
                {
                    if (string.IsNullOrEmpty(error)) error = "The fresh character preparation was replaced during appearance restoration.";
                    return false;
                }

                nativeNewGameCharacterArmed = false;
                // A fresh character has no prior payer credits: bind an empty marker to its Steam ID (WP-6 payer binding).
                LocalPayerCreditMarkerStore.Local.TryLoad(characterHandle.SteamId, PayerCreditMarker.Empty);
                pendingProfileInstalledBeforeSpawn = true;
                installedCharacterPreparation = preparation;
                installedCharacterAttempt = attempt;
                installedCharacterGame = game;
                installedCharacterSave = save;
                installedCharacterItem = target;
                installedCharacterParameters = targetParameters;
                storedIdentificationColor = null;
                CoopMod.Logger.LogInfo(
                    "[JoinerProfile] Accepted native fresh character before new-game spawn");
                if (Current()) return true;
                error = "The fresh character preparation was replaced after installation.";
                return false;
            }
            if (pendingLoadProfile == null && !typedCheckpointRequired)
            {
                if (!IsJoinerLoadContext())
                    return true;
                error =
                    "No verified Steam-ID character was prepared for this campaign load.";
                return false;
            }
            if (!SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(
                    characterHandle,
                    out Item loadedPlayer,
                    out CharacterHandleFailure loadedFailure))
            {
                error = "The character install target is unavailable (" +
                    loadedFailure + ").";
                return false;
            }
            if (save == null || loadedPlayer == null ||
                save.dungeon_seed != activeWorldSeed ||
                !ProfileBindingCurrent())
            {
                error = "The loaded campaign does not match the prepared character.";
                return false;
            }

            // Last gate before mutation. The record was already checked when it
            // was prepared; this refuses a profile bound to a different character
            // even if it reached the pending slot by another route.
            if (!profile.IsBoundToCharacter(characterHandle))
            {
                error =
                    "The prepared character record belongs to a different " +
                    "Steam-ID character.";
                return false;
            }

            target = loadedPlayer;
            targetParameters = loadedPlayer.GetParams();
            if (!Current())
            {
                error = "The prepared character target was replaced before installation.";
                return false;
            }
            ulong installSessionGeneration =
                SteamIdCharacterResolver.SessionGeneration;
            bool PassiveCurrent() =>
                ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(preparation, pendingCharacterContinuation) &&
                ReferenceEquals(profile, pendingLoadProfile) &&
                ReferenceEquals(characterHandle, pendingCharacterHandle) &&
                !rejectedPreparedLoad &&
                installSessionGeneration == SteamIdCharacterResolver.SessionGeneration &&
                ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(save, game?.save) &&
                string.Equals(revision, activeSaveHash, StringComparison.Ordinal) &&
                worldSeed == activeWorldSeed && TypedWorldCurrent() &&
                ReceivedInstallAttemptCurrent();
            bool ReceivedPostSpawnHandoffCurrent() =>
                receivedTypedCheckpoint && typedCheckpoint != null &&
                typedCheckpoint.IsReceivedEntrySource &&
                ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(preparation, pendingCharacterContinuation) &&
                ReferenceEquals(profile, pendingLoadProfile) &&
                ReferenceEquals(characterHandle, pendingCharacterHandle) &&
                !rejectedPreparedLoad &&
                installSessionGeneration == SteamIdCharacterResolver.SessionGeneration &&
                ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(save, game?.save) &&
                string.Equals(revision, activeSaveHash, StringComparison.Ordinal) &&
                worldSeed == activeWorldSeed && save.dungeon_seed == worldSeed &&
                ProfileBindingCurrent() && TypedWorldCurrent() &&
                receivedCheckpointTransport != null &&
                ReferenceEquals(SteamP2PManager.Instance,
                    receivedCheckpointTransport) &&
                receivedCheckpointSession != null &&
                ReferenceEquals(receivedCheckpointTransport.WorldEntryAdmissionSession,
                    receivedCheckpointSession) &&
                receivedCheckpointSession.Role == ActorOperationSessionRole.Client &&
                characterHandle != null &&
                receivedCheckpointSession.LocalActorSteamId == characterHandle.SteamId &&
                receivedCheckpointAttempt != null &&
                receivedCheckpointAttempt.MatchesSession(receivedCheckpointSession) &&
                receivedCheckpointAttempt.WorldGenerationId != 0UL &&
                receivedCheckpointAttempt.LoadId != 0UL &&
                receivedCheckpointAttempt.Contains(characterHandle.SteamId) &&
                ActorOperationSession.TryGetLocalBinding(
                    receivedCheckpointSession.LobbyId, characterHandle.SteamId,
                    out ActorOperationSessionBinding currentReceivedSession) &&
                ReferenceEquals(currentReceivedSession, receivedCheckpointSession) &&
                receivedCharacterSessionGeneration == installSessionGeneration &&
                SteamIdCharacterResolver.IsPassivelyCurrent(characterHandle,
                    preparation, receivedCharacterSessionGeneration) &&
                ReferenceEquals(receivedCheckpointTransport.ActiveWorldEntryAttempt,
                    receivedCheckpointAttempt) &&
                ReferenceEquals(installedCharacterPreparation, preparation) &&
                ReferenceEquals(installedCharacterAttempt, attempt) &&
                ReferenceEquals(installedCharacterGame, game) &&
                ReferenceEquals(installedCharacterSave, save) &&
                ReferenceEquals(installedCharacterItem, target) &&
                ReferenceEquals(installedCharacterParameters, targetParameters) &&
                ReferenceEquals(target?.GetParams(), targetParameters) &&
                ReferenceEquals(StartupSavedInventoryField?.GetValue(save), target);
            bool LiveLifetimeCurrent() =>
                receivedTypedCheckpoint
                    ? ReferenceEquals(game, MainGame.me) &&
                      ReferenceEquals(save, game?.save) &&
                      TypedWorldCurrent() &&
                      (ReferenceEquals(profile, pendingLoadProfile) ||
                       (pendingLoadProfile == null && appliedThisSession))
                    : ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                      ReferenceEquals(preparation, pendingCharacterContinuation) &&
                      ReferenceEquals(characterHandle, pendingCharacterHandle) &&
                      !rejectedPreparedLoad &&
                      installSessionGeneration == SteamIdCharacterResolver.SessionGeneration &&
                      ReferenceEquals(game, MainGame.me) &&
                      ReferenceEquals(save, game?.save) &&
                      string.Equals(revision, activeSaveHash, StringComparison.Ordinal) &&
                      worldSeed == activeWorldSeed &&
                      TypedWorldCurrent() &&
                      (ReferenceEquals(profile, pendingLoadProfile) ||
                       (pendingLoadProfile == null && appliedThisSession));
            if (!CharacterProfileInstallContext.TryCreate(
                    preparation, Current, PassiveCurrent, LiveLifetimeCurrent,
                    receivedTypedCheckpoint
                        ? ReceivedPostSpawnHandoffCurrent : null,
                    out installContext, out error))
                return false;
            CampaignBodyCapacitySource mixedSource = null;
            PreparedNativeMixedStatsCapture nativeMixedCapture = null;
            if (typedCheckpointRequired)
            {
                if (!PreparedNativeMixedStatsCapture.TryPrepareTypedCheckpoint(
                        save, loadedPlayer, typedCheckpoint, activeTypedWorldCustody,
                        out nativeMixedCapture, out error))
                {
                    error = "The selected checkpoint has no exact saved-host R8 mixed-stat source. " +
                        (string.IsNullOrEmpty(error) ? string.Empty : error);
                    return false;
                }
            }
            else if (!CampaignBodyCapacitySource.TryCreateNativeSaveImport(
                         activeSaveHash, activeWorldSeed,
                         out mixedSource) ||
                     !PreparedNativeMixedStatsCapture.TryPrepareNativeImport(
                         save, loadedPlayer, mixedSource,
                         PersonalMixedStatResiduals.CreateZero(), Current,
                         out nativeMixedCapture, out error))
            {
                error = "The loaded host save has no supported provisional mixed-stat projection. " +
                    (string.IsNullOrEmpty(error) ? string.Empty : error);
                return false;
            }
            if (!nativeMixedCapture.TryGetCampaignProjection(
                    out CampaignMixedStatValues campaignMixedStats, out error))
            {
                error = "The loaded save has no supported campaign mixed-stat projection. " +
                    (string.IsNullOrEmpty(error) ? string.Empty : error);
                return false;
            }
            CampaignBodyCapacitySource campaignSource =
                nativeMixedCapture.BodyCapacity?.Source;
            bool profileApplied = false;
            if (Current() && campaignSource != null)
            {
                if (typedCheckpointRequired)
                {
                    JoinerProfile.PreparedArtifactInstallImage artifactImage = null;
                    CampaignObligationsFailure artifactFailure =
                        CampaignObligationsFailure.InvalidContainer;
                    if (typedCharacter == null || typedSelectedProfile == null ||
                        !ReferenceEquals(profile, typedSelectedProfile) ||
                        !profile.TryPrepareTypedArtifactInstallImage(
                            typedCheckpoint, typedCharacter, save,
                            activeTypedWorldCustody,
                            out artifactImage, out artifactFailure) ||
                        artifactImage == null)
                    {
                        error = "The selected checkpoint artifact image could not be prepared (" +
                            artifactFailure + ").";
                        return false;
                    }

                    // The image changes only the detached selected profile's
                    // prepared item roots. Consume it once, after all parsing
                    // and admission work, immediately before native profile
                    // application. It is never re-created on the idempotent
                    // already-installed path above.
                    using (artifactImage)
                    {
                        string artifactError = string.Empty;
                        if (!Current() ||
                            !artifactImage.TryConsume(installContext, out artifactError) ||
                            !Current())
                        {
                            error = string.IsNullOrEmpty(artifactError)
                                ? "The selected checkpoint artifact image became stale before profile application."
                                : artifactError;
                            return false;
                        }

                        profileApplied = profile.ApplyToSavePlayer(
                            loadedPlayer, save, installContext,
                            campaignMixedStats, nativeMixedCapture, typedCheckpoint,
                            activeTypedWorldCustody);
                    }
                }
                else
                {
                    profileApplied = profile.ApplyToSavePlayer(
                        loadedPlayer, save, installContext,
                        campaignMixedStats, nativeMixedCapture, campaignSource);
                }
            }
            if (!profileApplied)
            {
                error = "The personal character record failed validation during install.";
                return false;
            }
            if (!Current())
            {
                error = "The prepared character target changed during installation.";
                return false;
            }
            GameRes loadedParams = loadedPlayer.GetParams();
            if (!ApplyPreparedTransferReset(installContext,
                    loadedParams, loadedPlayer, save, Current, out error))
                return false;
            if (!TryApplyPreparedLocalDeviceState(installContext,
                    loadedParams, loadedPlayer, save, Current, out error))
            {
                return false;
            }
            if (!Current())
            {
                error = "The prepared character target changed during local settings restoration.";
                return false;
            }
            if (!profile.TryInstallCosmetics(characterHandle, Current, out error))
                return false;
            if (!Current())
            {
                error = "The prepared character target changed during appearance restoration.";
                return false;
            }

            pendingProfileInstalledBeforeSpawn = true;
            installedCharacterPreparation = preparation;
            installedCharacterAttempt = attempt;
            installedCharacterGame = game;
            installedCharacterSave = save;
            installedCharacterItem = target;
            installedCharacterParameters = targetParameters;
            storedIdentificationColor = profile.IdentificationColor;
            CoopMod.Logger.LogInfo(
                $"[JoinerProfile] Installed Steam-ID character before player spawn " +
                $"(hash={ShortHash(activeSaveHash)}, " +
                $"inventory={profile.InventoryCount}, " +
                $"parameters={profile.CharacterParameterCount})");
            if (!Current())
            {
                error = "The prepared character load was replaced after installation.";
                return false;
            }
            object partyReceiptPublicationToken = null;
            if (typedCheckpointRequired && typedCheckpoint != null &&
                typedCharacter != null && receivedTypedCheckpoint)
                TryRecordReceivedPartyCheckpointLoad(typedCheckpoint, typedCharacter,
                    preparation, attempt, game, save, target, targetParameters,
                    receivedCheckpointTransport, receivedCheckpointSession,
                    receivedCheckpointAttempt, PartyInstallationCurrent,
                    PassivePartyInstallationCurrent,
                    publicationToken => partyReceiptPublicationToken = publicationToken);
            bool currentAfterPartyReceipt = Current();
            if (receivedTypedCheckpoint && currentAfterPartyReceipt)
                currentAfterPartyReceipt = PassivePartyInstallationCurrent();
            if (receivedTypedCheckpoint && !currentAfterPartyReceipt)
            {
                TryRevokeReceivedPartyCheckpointLoad(typedCheckpoint, typedCharacter,
                    receivedCheckpointTransport, receivedCheckpointSession,
                    receivedCheckpointAttempt, partyReceiptPublicationToken);
                error = "The prepared character load was replaced after installation.";
                return false;
            }
            if (currentAfterPartyReceipt) return true;
            error = "The prepared character load was replaced after installation.";
            return false;
        }

        private static bool ApplyPreparedTransferReset(
            CharacterProfileInstallContext context,
            GameRes parameters,
            Item player,
            GameSave save,
            Func<bool> isCurrent,
            out string error)
        {
            error = "the prepared transfer-reset lane is unavailable";
            if (context == null || parameters == null || player == null || save == null ||
                isCurrent == null || !ReferenceEquals(context.Player, player) ||
                !ReferenceEquals(context.Save, save) ||
                !ReferenceEquals(context.Parameters, parameters))
                return false;

            string[] resetKeys;
            try
            {
                resetKeys = PlayerGameResTransferReset.GetPreparedWriteKeys(
                    parameters.Types);
            }
            catch (Exception ex)
            {
                error = "the transfer-reset key set could not be prepared: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
            if (!context.TryEnterPreparedParameterMutation(player, save,
                    PreparedProfileParameterWriteLane.TransferReset,
                    out IDisposable scope, out error))
                return false;

            try
            {
                using (scope)
                {
                    PlayerGameResTransferReset.Apply(parameters.Types,
                        (key, value) =>
                        {
                            RequirePreparedTarget(isCurrent);
                            parameters.Set(key, value);
                            RequirePreparedTarget(isCurrent);
                        });
                    for (int index = 0; index < resetKeys.Length; index++)
                    {
                        RequirePreparedTarget(isCurrent);
                        float actual = parameters.Get(resetKeys[index], 0f);
                        RequirePreparedTarget(isCurrent);
                        if (actual != 0f)
                        {
                            error = "a transfer-reset value failed its exact readback";
                            return false;
                        }
                    }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "the prepared transfer reset could not be applied: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
        }

        private static bool TryApplyPreparedLocalDeviceState(
            CharacterProfileInstallContext context,
            GameRes parameters,
            Item player,
            GameSave save,
            Func<bool> isCurrent,
            out string error)
        {
            error = "the prepared local-device lane is unavailable";
            if (context == null || parameters == null || player == null || save == null ||
                isCurrent == null || !ReferenceEquals(context.Player, player) ||
                !ReferenceEquals(context.Save, save) ||
                !ReferenceEquals(context.Parameters, parameters) ||
                !context.TryEnterPreparedParameterMutation(player, save,
                    PreparedProfileParameterWriteLane.LocalDevice,
                    out IDisposable scope, out error))
                return false;

            using (scope)
            {
                if (!LocalConfigurationGameResStore.ApplyForJoiner(
                        parameters, out error, isCurrent) || !isCurrent())
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the local-device profile target changed during apply";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static void RequirePreparedTarget(Func<bool> current)
        {
            if (!current()) throw new InvalidOperationException("The prepared character load was replaced.");
        }

        private static bool TypedCheckpointBytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private bool TryPromoteTypedProfileToRestoreContinuation(
            object attempt, CharacterHandleContinuation preparation,
            JoinerProfile expectedDraft, JoinerProfile selectedProfile,
            out string error)
        {
            error = "The typed character could not take ownership of its restore continuation.";
            PreparedRestoreContinuationBinding binding = activeRestoreContinuation;
            if (attempt == null || preparation == null || selectedProfile == null ||
                binding == null || binding.TypedProfilePromoted ||
                !ReferenceEquals(binding.Attempt, attempt) ||
                !ReferenceEquals(binding.Preparation, preparation) ||
                !ReferenceEquals(binding.InitialProfile, expectedDraft) ||
                !ReferenceEquals(binding.Profile, expectedDraft) ||
                !ReferenceEquals(preparedCharacterLoadAttempt, attempt) ||
                !ReferenceEquals(pendingCharacterContinuation, preparation) ||
                !ReferenceEquals(pendingLoadProfile, expectedDraft) ||
                rejectedPreparedLoad || applyCoroutine == null)
                return false;

            // This is the sole allowed profile identity transition for this
            // already-started coroutine: exact attempt + continuation + initial
            // draft, once. A later replacement cannot be adopted by this token.
            binding.Profile = selectedProfile;
            binding.TypedProfilePromoted = true;
            pendingLoadProfile = selectedProfile;
            if (!ReferenceEquals(activeRestoreContinuation, binding) ||
                !ReferenceEquals(preparedCharacterLoadAttempt, attempt) ||
                !ReferenceEquals(pendingCharacterContinuation, preparation) ||
                !ReferenceEquals(pendingLoadProfile, selectedProfile))
            {
                rejectedPreparedLoad = true;
                return false;
            }
            error = string.Empty;
            return true;
        }

        private bool IsAuthenticatedTypedHostInstallContext(
            TypedCheckpointCustody typedCheckpoint, object activeWorldCustody,
            GameSave exactSave, SteamIdCharacterHandle localCharacter)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (typedCheckpoint == null || activeWorldCustody == null ||
                exactSave == null || localCharacter == null ||
                localCharacter.SteamId == 0UL || !SteamManager.Initialized ||
                lobby?.IsInLobby != true || !lobby.IsHost || coop == null)
                return false;

            // A freshly connected lobby host has not yet crossed the native
            // local-spawn boundary that enables online co-op. Permit only the
            // exact typed existing-save entry that was captured before this
            // install prefix; never treat the lobby role alone as authority.
            INativeTypedHostInstallAdmission pendingHostEntry =
                pendingNativeTypedHostActivationEntry;
            if (!coop.IsOnlineCoopEnabled || !coop.IsHost)
                return pendingHostEntry != null &&
                    pendingHostEntry.IsCurrentForPendingInstall(typedCheckpoint,
                        activeWorldCustody, exactSave, localCharacter);

            CSteamID localActor = SteamUser.GetSteamID();
            if (localActor == CSteamID.Nil ||
                localActor.m_SteamID != localCharacter.SteamId ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) ||
                !ReferenceEquals(coop, OnlineCoopManager.Instance) ||
                !typedCheckpoint.IsCurrentForDecodedSave(exactSave) ||
                !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, exactSave, typedCheckpoint))
                return false;

            // Do not equate the saved native host actor with the current local
            // profile owner. A host may load a selected checkpoint whose native
            // saved-host row names a different actor; the exact active typed
            // custody plus local Steam identity authorize the local owner row.
            return ReferenceEquals(lobby, SteamLobbyManager.Instance) &&
                lobby.IsInLobby && lobby.IsHost &&
                ReferenceEquals(coop, OnlineCoopManager.Instance) &&
                coop.IsOnlineCoopEnabled && coop.IsHost &&
                typedCheckpoint.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, exactSave, typedCheckpoint);
        }

        private bool IsPreparedInstallTargetCurrent(
            CharacterHandleContinuation preparation, JoinerProfile profile,
            SteamIdCharacterHandle handle, GameSave save, Item target,
            bool typedCheckpointRequired, TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody)
        {
            if (preparation == null || target == null || rejectedPreparedLoad ||
                !ReferenceEquals(preparation, pendingCharacterContinuation) ||
                !ReferenceEquals(profile, pendingLoadProfile) ||
                !ReferenceEquals(handle, pendingCharacterHandle) ||
                !ReferenceEquals(save, MainGame.me?.save) ||
                (!IsJoinerLoadContext() &&
                 !(typedCheckpointRequired &&
                   IsAuthenticatedTypedHostInstallContext(
                       typedCheckpoint, activeWorldCustody, save, handle))))
                return false;
            if (!SteamIdCharacterResolver.TryResume(preparation, out var resumed, out _) ||
                !ReferenceEquals(resumed, handle) ||
                !SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(handle, out var current, out _) ||
                !ReferenceEquals(current, target)) return false;
            // Steam/native getter callbacks above may have prepared another load.
            return !rejectedPreparedLoad &&
                ReferenceEquals(preparation, pendingCharacterContinuation) &&
                ReferenceEquals(profile, pendingLoadProfile) &&
                ReferenceEquals(handle, pendingCharacterHandle) &&
                ReferenceEquals(save, MainGame.me?.save) &&
                (IsJoinerLoadContext() ||
                 typedCheckpointRequired &&
                 IsAuthenticatedTypedHostInstallContext(
                     typedCheckpoint, activeWorldCustody, save, handle)) &&
                SteamIdCharacterResolver.TryResume(preparation, out resumed, out _) &&
                ReferenceEquals(resumed, handle);
        }


        private IEnumerator ApplyAfterFreshPlayerReady(
            WorldGameObject playerBeforeLoad,
            CharacterHandleContinuation continuation,
            PreparedRestoreContinuationBinding continuationBinding = null)
        {
            // Iterator bodies do not execute at construction. Capture ownership
            // here, before native StartCoroutine can synchronously reenter.
            PreparedRestoreContinuationBinding binding = continuationBinding ??
                activeRestoreContinuation;
            return ApplyAfterFreshPlayerReadyCore(playerBeforeLoad, continuation,
                binding);
        }

        private IEnumerator ApplyAfterFreshPlayerReadyCore(
            WorldGameObject playerBeforeLoad,
            CharacterHandleContinuation continuation,
            PreparedRestoreContinuationBinding binding)
        {
            string failure = string.Empty;
            object restoreAttempt = binding?.Attempt;
            JoinerProfile profile = binding?.Profile;
            // The profile belongs to the same preparation as this enumerator;
            // never reread a replacement attempt's pending record after a yield.
            bool OwnsRestore() => ReferenceEquals(restoreAttempt, preparedCharacterLoadAttempt) &&
                OwnsPreparedContinuation(continuation) &&
                binding != null &&
                ReferenceEquals(activeRestoreContinuation, binding) &&
                ReferenceEquals(binding.Attempt, restoreAttempt) &&
                ReferenceEquals(binding.Preparation, continuation) &&
                (ReferenceEquals(binding.Profile, pendingLoadProfile) ||
                 (pendingLoadProfile == null && appliedThisSession));
            bool AdoptOwnedTypedProfilePromotion()
            {
                if (binding == null) return false;
                if (ReferenceEquals(profile, binding.Profile)) return true;
                if (!binding.TypedProfilePromoted ||
                    !ReferenceEquals(profile, binding.InitialProfile) ||
                    !ReferenceEquals(binding.Profile, pendingLoadProfile) ||
                    !ReferenceEquals(binding.Attempt, preparedCharacterLoadAttempt) ||
                    !ReferenceEquals(binding.Preparation, pendingCharacterContinuation))
                    return false;
                profile = binding.Profile;
                return true;
            }
            WorldGameObject player = null;
            GameSave liveSave = null;
            Item liveData = null;
            GameRes liveParameters = null;
            bool Current()
            {
                if (!AdoptOwnedTypedProfilePromotion() || !OwnsRestore() ||
                    !ReferenceEquals(profile, pendingLoadProfile) ||
                    !pendingProfileInstalledBeforeSpawn ||
                    !ReferenceEquals(installedCharacterPreparation, continuation) ||
                    !ReferenceEquals(installedCharacterAttempt, restoreAttempt) ||
                    !ReferenceEquals(installedCharacterGame, MainGame.me) ||
                    !ReferenceEquals(installedCharacterSave, liveSave) ||
                    !ReferenceEquals(installedCharacterItem, liveData) ||
                    !ReferenceEquals(installedCharacterParameters, liveParameters) ||
                    !ReferenceEquals(MainGame.me?.save, liveSave) ||
                    !TryResolveFreshPlayer(continuation, playerBeforeLoad, out var current, out _) ||
                    !ReferenceEquals(current, player) || !ReferenceEquals(current.data, liveData) ||
                    !ReferenceEquals(current.data.GetParams(), liveParameters))
                    return false;
                return OwnsRestore() &&
                    ReferenceEquals(profile, pendingLoadProfile) &&
                    ReferenceEquals(MainGame.me?.save, liveSave);
            }
            try
            {
                if (!OwnsRestore())
                    yield break;
                float deadline =
                    Time.realtimeSinceStartup + ApplyPollTimeoutSeconds;
                while (Time.realtimeSinceStartup < deadline)
                {
                    if (!OwnsRestore()) yield break;
                    if (!TryResolveFreshPlayer(
                            continuation,
                            playerBeforeLoad,
                            out player,
                            out CharacterHandleFailure handleFailure))
                    {
                        if (handleFailure != CharacterHandleFailure.LiveCharacterUnavailable)
                        {
                            failure = "character continuation rejected (" + handleFailure + ")";
                            break;
                        }
                    }
                    else
                        break;
                    yield return new WaitForSecondsRealtime(ApplyPollIntervalSeconds);
                }

                if (string.IsNullOrEmpty(failure) && player == null)
                    failure = "live-player apply timeout";
                else if (string.IsNullOrEmpty(failure))
                {
                    if (!AdoptOwnedTypedProfilePromotion())
                        failure = "the typed profile was not promoted by this restore continuation";
                    liveSave = MainGame.me?.save;
                    liveData = player.data;
                    liveParameters = liveData.GetParams();
                    // Vanilla has completed SpawnPlayer. Retain this exact
                    // save/item/actor across the final carried-object frame.
                    yield return null;
                    if (!Current())
                        failure = "character preparation or live target changed after spawn";
                    else if (profile == null)
                        failure = "pre-spawn character install was not available";
                    else if (!MixedCharacterLiveCustody.TryGetPendingFor(
                            continuation, player, Current,
                            out MixedCharacterLiveCustody stagedCustody))
                        failure = "prepared mixed-stat custody is unavailable after spawn";
                    else if (MixedStatOperationBindings.TryCapture(
                            MixedStatOperationKind.OwnerResidualCapture, 0UL,
                            stagedCustody.Handle?.SteamId ?? 0UL, liveParameters,
                            () => stagedCustody.IsPreparationStillCurrentPassive,
                            0UL, null, null,
                            out MixedStatOperationBinding activationBinding,
                            out string custodyError, duringInstall: true) ==
                            MixedStatBindingStatus.Refused)
                        failure = custodyError;
                    else if (!MixedCharacterLiveCustody.TryActivatePreparedProfile(
                            stagedCustody, player, Current,
                            () => stagedCustody.IsPreparationStillCurrentPassive,
                            activationBinding, out _, out custodyError))
                        failure = string.IsNullOrEmpty(custodyError)
                            ? "prepared mixed-stat custody could not activate after spawn"
                            : custodyError;
                    else
                    {
                        try
                        {
                            if (!profile.TryApplyOverheadItemToLivePlayer(player, Current, out failure))
                                failure = string.IsNullOrEmpty(failure)
                                    ? "carried-item restore was rejected" : failure;
                            else if (!Current())
                                failure = "character preparation changed during carried-item restoration";
                            else
                            {
                                string liveInventory = string.Empty;
                                Action[] steps =
                                {
                                    QuestSideEffectSync.ReconcileCurrentQuestEffects,
                                    QuestSideEffectSync.ReconcileSucceededQuestEffects,
                                    QuestSync.ReconcileCurrentTaskMilestones,
                                    QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants,
                                    () => liveInventory = DescribeLiveInventory(player),
                                    () => CoopMod.Logger.LogInfo(
                                        $"[JoinerProfile] Completed live character " +
                                        $"restore (inventory={profile.InventoryCount}, " +
                                        $"toolbelt={profile.ToolbeltCount}, " +
                                        $"money={profile.Money:F2}, " +
                                        $"overhead={profile.OverheadItemId}, " +
                                        $"parameters={profile.CharacterParameterCount}, " +
                                        $"items={liveInventory})"),
                                    RefreshPersonalStateUi
                                };
                                for (int i = 0; i < steps.Length; i++)
                                {
                                    if (!Current())
                                    {
                                        failure = "character preparation changed before restore continuation";
                                        break;
                                    }
                                    steps[i]();
                                    if (!Current())
                                    {
                                        failure = "character preparation changed during restore continuation";
                                        break;
                                    }
                                }
                                if (string.IsNullOrEmpty(failure) && Current())
                                {
                                    MarkAppliedForSession();
                                    pendingLoadProfile = null;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            failure = "live character restore failed: " +
                                StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                        }
                    }
                }
            }
            finally
            {
                // Stop/dispose may run an old iterator after another request
                // installed its coroutine. Only this exact attempt owns cleanup.
                if (OwnsRestore())
                {
                    applyCoroutine = null;
                    if (pendingLoadProfile == null && appliedThisSession &&
                        ReferenceEquals(activeRestoreContinuation, binding))
                        activeRestoreContinuation = null;
                }
            }

            if (!string.IsNullOrEmpty(failure) && OwnsRestore())
                AbortFailedLiveCharacterRestore(failure, continuation);
        }

        private bool OwnsPreparedContinuation(CharacterHandleContinuation continuation)
        {
            return continuation != null &&
                ReferenceEquals(continuation, pendingCharacterContinuation);
        }

        private void AbortFailedLiveCharacterRestore(
            string reason, CharacterHandleContinuation expectedPreparation = null)
        {
            CharacterHandleContinuation preparation = expectedPreparation ?? pendingCharacterContinuation;
            if (expectedPreparation != null && !OwnsPreparedContinuation(expectedPreparation))
                return;
            object attempt = preparedCharacterLoadAttempt;
            ulong session = SteamIdCharacterResolver.SessionGeneration;
            bool cleared = false;
            bool OwnsFailureScope()
            {
                if (!ReferenceEquals(attempt, preparedCharacterLoadAttempt) ||
                    session != SteamIdCharacterResolver.SessionGeneration) return false;
                if (!ReferenceEquals(pendingCharacterContinuation, preparation) &&
                    !(cleared && pendingCharacterContinuation == null)) return false;
                // A reconnect may rotate the registry before replacing manager
                // fields. Never let an old failure revoke that new admission.
                if (preparation != null &&
                    !SteamIdCharacterResolver.TryResume(preparation, out _, out _) &&
                    SteamIdCharacterResolver.TryResolveLocal(out _, out _)) return false;
                return ReferenceEquals(attempt, preparedCharacterLoadAttempt) &&
                    session == SteamIdCharacterResolver.SessionGeneration &&
                    (ReferenceEquals(pendingCharacterContinuation, preparation) ||
                     (cleared && pendingCharacterContinuation == null));
            }
            bool Step(string name, Action action)
            {
                if (!OwnsFailureScope()) return false;
                TryLiveRestoreFailureStep(name, action);
                return OwnsFailureScope();
            }
            if (!OwnsFailureScope()) return;
            rejectedPreparedLoad = true;
            if (!Step("close personal trades", () => PlayerTradeManager.Instance?.Shutdown())) return;
            SteamIdCharacterResolver.EndSession();
            string boundedReason = StateOwnershipPolicy.BoundDiagnosticKey(
                string.IsNullOrEmpty(reason)
                    ? "unspecified live character restore failure"
                    : reason);
            if (!Step(
                "record the character-restore rejection",
                () => CoopMod.Logger.LogError(
                    "[JoinerProfile] Refusing the partially restored player: " +
                    boundedReason))) return;

            // This failure happens after StartPlayingGame has already spawned a
            // player, so the pre-spawn patch's private rejection helper is no longer
            // callable. Tear down every subsystem independently here; one cleanup
            // exception must not leave the client in a half-restored session.
            if (!OwnsFailureScope()) return;
            TryLiveRestoreFailureStep(
                "cancel the prepared character",
                () => CancelPreparedCharacterLoad(boundedReason, preparation));
            cleared = pendingCharacterContinuation == null;
            if (!OwnsFailureScope()) return;
            if (!Step(
                "abort the loading presentation",
                () => GameLoadSync.Instance?.AbortClientLoadPresentation())) return;
            if (!Step(
                "clear multiplayer session state",
                LobbyGUI.ClearMultiplayerSession)) return;
            if (!Step(
                "disable online co-op",
                () => OnlineCoopManager.Instance?.DisableOnlineCoop())) return;
            if (!Step(
                "leave the Steam lobby",
                () => SteamLobbyManager.Instance?.LeaveLobby(
                    "character_restore_rejected"))) return;
            if (!Step(
                "stop the partially loaded game",
                () => GUIElements.me?.saves?.StopPlayingGame())) return;
            if (!Step(
                "hide the rejected loading screen",
                LoadingGUI.HideImmediate)) return;
            if (!Step(
                "hide the rejected loading background",
                () => LoadingGUI.ShowBlackBackground(false, false))) return;
            if (!Step(
                "open the main menu",
                () => GUIElements.me?.main_menu?.Open(true))) return;
            Step(
                "show the character-restore rejection",
                () => GUIElements.me?.dialog?.OpenOK(
                    "Could not restore your multiplayer character. " +
                    boundedReason));
        }

        private static bool TryLiveRestoreFailureStep(
            string step,
            Action action)
        {
            try
            {
                action?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    CoopMod.Logger.LogError(
                        $"[JoinerProfile] Could not {step}: {ex.Message}");
                }
                catch
                {
                    // Failure teardown must continue even if diagnostics fail.
                }
                return false;
            }
        }


        private bool TryResolveFreshPlayer(
            CharacterHandleContinuation continuation,
            WorldGameObject playerBeforeLoad,
            out WorldGameObject player,
            out CharacterHandleFailure failure)
        {
            player = null;
            if (continuation == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }
            if (!OwnsPreparedContinuation(continuation) || rejectedPreparedLoad)
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    continuation,
                    out SteamIdCharacterHandle handle,
                    out failure))
            {
                return false;
            }
            if (!OwnsPreparedContinuation(continuation) ||
                !object.ReferenceEquals(handle, pendingCharacterHandle))
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }
            GameSave save = MainGame.me?.save;
            if (!MainGame.game_started || save == null ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out player,
                    out failure) ||
                (playerBeforeLoad != null &&
                 object.ReferenceEquals(player, playerBeforeLoad)))
            {
                player = null;
                if (failure == CharacterHandleFailure.None)
                    failure = CharacterHandleFailure.LiveCharacterUnavailable;
                return false;
            }

            if (!OwnsPreparedContinuation(continuation) || rejectedPreparedLoad ||
                !ReferenceEquals(handle, pendingCharacterHandle) ||
                !ReferenceEquals(save, MainGame.me?.save) ||
                !ReferenceEquals(player, MainGame.me?.player) ||
                !SteamIdCharacterResolver.TryResume(continuation, out var finalHandle, out _) ||
                !ReferenceEquals(finalHandle, handle))
            {
                player = null;
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

    }
}
