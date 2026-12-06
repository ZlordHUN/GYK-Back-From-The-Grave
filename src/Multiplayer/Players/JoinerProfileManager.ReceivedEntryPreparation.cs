using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
        internal static Action BeforeReceivedNativeEntryPreparationForTest;
#endif

        /// <summary>
        /// How one call of <see cref="TryPrepareReceivedNativeEntry"/> runs.
        /// <c>SinglePhase</c> is the shipped newcomer path: an admitted typed
        /// record is installed in the same call. <c>Probe</c> is phase A of a
        /// returning entry: it stops right after the typed admit, makes no
        /// destructive call, writes no field and no verified-head memo, and
        /// reports the candidate in the probe. <c>LocalInstall</c> is phase B
        /// after a verified Current or CarryForward: it re-admits on fresh state
        /// and installs only if the re-run claim equals the claim that was sent.
        /// <c>Capsule</c> is phase B for every other outcome: the typed admit is
        /// skipped and the exact received capsule bytes are installed.
        /// </summary>
        internal enum ReturningEntryMode : byte
        {
            SinglePhase = 0,
            Probe = 1,
            LocalInstall = 2,
            Capsule = 3
        }

        /// <summary>
        /// Carries one probe's outputs out of the preparation, and in phase B
        /// the claim the host verified. Nothing here is installed by itself.
        /// </summary>
        internal sealed class ReturningEntryProbe
        {
            /// <summary>True when the typed admit found a local record this call can install.</summary>
            internal bool Candidate;
            /// <summary>The 105-byte claim the probe built from the local record (null when none).</summary>
            internal byte[] ClaimPayload;
            /// <summary>Phase B input: the claim the host verified; the re-run must build the same bytes.</summary>
            internal byte[] ExpectedClaimPayload;
            /// <summary>The served revision and digest of the admitted local record.</summary>
            internal ulong ServedRevision;
            internal byte[] ServedDigest;
        }

        /// <summary>
        /// Phase selection for the next <see cref="TryAdmitTypedReturningEntry"/>
        /// call made inside <see cref="TryPrepareReceivedNativeEntry"/>. It is
        /// set and cleared around that call on the main thread, so the hook keeps
        /// its shipped signature.
        /// </summary>
        private ReturningEntryMode returningEntryMode = ReturningEntryMode.SinglePhase;
        private ReturningEntryProbe returningEntryProbe;

        /// <summary>
        /// Typed-entry ordinary-return hook. Declared here because every reduced
        /// test project links this partial; the shipped manager implements it
        /// beside the ordinary-return caller. With no implementation the call is
        /// removed and the received checkpoint's own exact capsule is used.
        /// </summary>
        partial void TryAdmitTypedReturningEntry(
            SaveTransferManager.ReceivedTypedEntryMaterialization materialization,
            SteamIdCharacterHandle handle, CharacterHandleContinuation continuation,
            int destinationWorldSeed, byte[] exactCapsuleBytes,
            CampaignRevisionReference exactReference,
            Func<bool> isCurrent, ref bool admitted,
            ref JoinerProfile admittedProfile, ref string refusal);

        /// <summary>
        /// Prepares only this client's own Steam-ID character from the exact
        /// received typed checkpoint. It deliberately does not consult the
        /// local profile cache or enroll a missing character. When it refuses
        /// after installing its own attempt, <paramref name="leftAttempt"/> and
        /// <paramref name="leftPreparation"/> name exactly what it left
        /// installed, while that is still this manager's current identity;
        /// otherwise they are null.
        /// </summary>
        internal bool TryPrepareReceivedNativeEntry(
            SaveTransferManager.ReceivedTypedEntryMaterialization exactMaterialization,
            ReturningEntryMode mode,
            ReturningEntryProbe probe,
            out CharacterHandleContinuation preparation,
            out object preparationAttempt,
            out object leftAttempt,
            out CharacterHandleContinuation leftPreparation,
            out string error)
        {
            preparation = null;
            preparationAttempt = null;
            leftAttempt = null;
            leftPreparation = null;
            error = string.Empty;
            if (exactMaterialization == null ||
                (mode == ReturningEntryMode.Probe || mode == ReturningEntryMode.LocalInstall) &&
                probe == null)
            {
                error = "The received checkpoint materialization is unavailable.";
                return false;
            }
            if (probe != null)
            {
                probe.Candidate = false;
                if (mode == ReturningEntryMode.Probe)
                {
                    probe.ClaimPayload = null;
                    probe.ServedDigest = null;
                    probe.ServedRevision = 0UL;
                }
            }

            // Capture the prior attempt and every root that can be replaced by
            // Steam, resolver, coroutine or typed-owner callbacks before asking
            // any of those authorities a question.
            object entryAttempt = preparedCharacterLoadAttempt;
            CharacterHandleContinuation entryContinuation = pendingCharacterContinuation;
            MixedCharacterLiveCustody.CaptureForContinuation(entryContinuation,
                out MixedCharacterLiveCustody entryMixedPending,
                out MixedCharacterLiveCustody entryMixedActive);
            JoinerProfile entryProfile = pendingLoadProfile;
            SteamIdCharacterHandle entryHandle = pendingCharacterHandle;
            FrozenCampaignCharacterCapsule entrySource = activeSourceCapsuleCustody;
            PreparedRestoreContinuationBinding entryRestore = activeRestoreContinuation;
            Coroutine entryCoroutine = applyCoroutine;
            CharacterHandleContinuation entryInstalledPreparation = installedCharacterPreparation;
            object entryInstalledAttempt = installedCharacterAttempt;
            MainGame entryInstalledGame = installedCharacterGame;
            GameSave entryInstalledSave = installedCharacterSave;
            Item entryInstalledItem = installedCharacterItem;
            GameRes entryInstalledParameters = installedCharacterParameters;
            bool entryRejected = rejectedPreparedLoad;
            bool entryApplied = appliedThisSession;
            bool entryWasJoiner = wasJoinerSessionActive;
            bool entryInstalledBeforeSpawn = pendingProfileInstalledBeforeSpawn;
            bool entryFreshCharacterArmed = nativeNewGameCharacterArmed;
            string entryHash = activeSaveHash;
            int entryWorldSeed = activeWorldSeed;
            CharacterIdentificationColor entryIdentificationColor = storedIdentificationColor;
            ulong entryResolverGeneration = SteamIdCharacterResolver.SessionGeneration;
            bool entryResolverActive = SteamIdCharacterResolver.IsSessionActive;
            MainGame entryGame = MainGame.me;
            GameSave entrySave = entryGame?.save;
            object entryWorldRoot = entryGame?.world_root;
            SaveSlotData entrySlot = entryGame?.save_slot;
            WorldGameObject entryPlayer = entryGame?.player;
            Item entryPlayerItem = entryPlayer?.data;
            GameRes entryPlayerParameters = entryPlayerItem?.GetParams();
            bool entryGameStarted = MainGame.game_started;
            SteamLobbyManager entryLobby = SteamLobbyManager.Instance;
            ulong entryLobbyId = entryLobby?.CurrentLobbyID.m_SteamID ?? 0UL;
            bool entryInLobby = entryLobby?.IsInLobby == true;
            OnlineCoopManager entryOnline = OnlineCoopManager.Instance;
            bool entryOnlineEnabled = entryOnline?.IsOnlineCoopEnabled == true;
            bool entryOnlineHost = entryOnline?.IsHost == true;

            SaveTransferManager.ReceivedTypedEntryPreparation typedPreparation =
                exactMaterialization.Preparation;
            TypedCheckpointCustody custody = typedPreparation?.Custody;
            GameSave exactDecodedSave = exactMaterialization.DecodedSave;
            object exactDecodedMap = exactMaterialization.DecodedMap;
            CampaignRevisionReference exactReference = exactMaterialization.Reference;
            CheckpointNativeMetadataEvidence exactEvidence =
                exactMaterialization.NativeMetadataEvidence;
            ulong actorSteamId = exactMaterialization.ActorSteamId;
            int worldSeed = custody?.NativeWorldSeed ?? -1;
            byte[] nativeDigest = exactMaterialization.GetNativeDataDigest();

            bool EntryRootsCurrent(bool restoreStopped = false)
            {
                return ReferenceEquals(Instance, this) &&
                    ReferenceEquals(entryAttempt, preparedCharacterLoadAttempt) &&
                    ReferenceEquals(entryContinuation, pendingCharacterContinuation) &&
                    ReferenceEquals(entryProfile, pendingLoadProfile) &&
                    ReferenceEquals(entryHandle, pendingCharacterHandle) &&
                    ReferenceEquals(entrySource, activeSourceCapsuleCustody) &&
                    ReferenceEquals(entryRestore, activeRestoreContinuation) &&
                    entryRejected == rejectedPreparedLoad &&
                    entryApplied == appliedThisSession &&
                    entryWasJoiner == wasJoinerSessionActive &&
                    entryInstalledBeforeSpawn == pendingProfileInstalledBeforeSpawn &&
                    entryFreshCharacterArmed == nativeNewGameCharacterArmed &&
                    string.Equals(entryHash, activeSaveHash, StringComparison.Ordinal) &&
                    entryWorldSeed == activeWorldSeed &&
                    ReferenceEquals(entryIdentificationColor, storedIdentificationColor) &&
                    entryResolverGeneration == SteamIdCharacterResolver.SessionGeneration &&
                    entryResolverActive == SteamIdCharacterResolver.IsSessionActive &&
                    ReferenceEquals(entryGame, MainGame.me) &&
                    ReferenceEquals(entrySave, entryGame?.save) &&
                    ReferenceEquals(entryWorldRoot, entryGame?.world_root) &&
                    ReferenceEquals(entrySlot, entryGame?.save_slot) &&
                    ReferenceEquals(entryPlayer, entryGame?.player) &&
                    ReferenceEquals(entryPlayerItem, entryPlayer?.data) &&
                    ReferenceEquals(entryPlayerParameters, entryPlayerItem?.GetParams()) &&
                    entryGameStarted == MainGame.game_started &&
                    ReferenceEquals(entryLobby, SteamLobbyManager.Instance) &&
                    entryLobbyId == (entryLobby?.CurrentLobbyID.m_SteamID ?? 0UL) &&
                    entryInLobby == (entryLobby?.IsInLobby == true) &&
                    ReferenceEquals(entryOnline, OnlineCoopManager.Instance) &&
                    entryOnlineEnabled == (entryOnline?.IsOnlineCoopEnabled == true) &&
                    entryOnlineHost == (entryOnline?.IsHost == true) &&
                    (restoreStopped
                        ? applyCoroutine == null &&
                          installedCharacterPreparation == null &&
                          installedCharacterAttempt == null &&
                          installedCharacterGame == null &&
                          installedCharacterSave == null &&
                          installedCharacterItem == null &&
                          installedCharacterParameters == null
                        : ReferenceEquals(entryCoroutine, applyCoroutine) &&
                          ReferenceEquals(entryInstalledPreparation, installedCharacterPreparation) &&
                          ReferenceEquals(entryInstalledAttempt, installedCharacterAttempt) &&
                          ReferenceEquals(entryInstalledGame, installedCharacterGame) &&
                          ReferenceEquals(entryInstalledSave, installedCharacterSave) &&
                          ReferenceEquals(entryInstalledItem, installedCharacterItem) &&
                          ReferenceEquals(entryInstalledParameters, installedCharacterParameters)) &&
                    ReferenceEquals(typedPreparation?.Custody, custody) &&
                    ReferenceEquals(exactMaterialization.Preparation, typedPreparation) &&
                    ReferenceEquals(exactMaterialization.DecodedSave, exactDecodedSave) &&
                    ReferenceEquals(exactMaterialization.DecodedMap, exactDecodedMap) &&
                    ReferenceEquals(exactDecodedSave?.map, exactDecodedMap) &&
                    ReferenceEquals(exactMaterialization.Reference, exactReference) &&
                    ReferenceEquals(exactMaterialization.NativeMetadataEvidence, exactEvidence) &&
                    actorSteamId != 0UL;
            }

            bool ExactSourceCurrent()
            {
                if (typedPreparation == null || custody == null ||
                    exactDecodedSave == null || exactDecodedMap == null ||
                    exactReference == null || exactEvidence == null ||
                    nativeDigest == null || nativeDigest.Length != 32 ||
                    worldSeed < 0 ||
                    !ReferenceEquals(custody.DecodedSave, exactDecodedSave) ||
                    !ReferenceEquals(custody.DecodedMap, exactDecodedMap) ||
                    !ReferenceEquals(exactDecodedSave.map, exactDecodedMap) ||
                    !ReferenceEquals(custody.SelectedManifest, typedPreparation.Manifest) ||
                    !ReferenceEquals(custody.SelectedReference, exactReference) ||
                    !ReferenceEquals(custody.NativeMetadataEvidence, exactEvidence) ||
                    !exactReference.Equals(custody.SelectedReference) ||
                    !exactEvidence.SourceReference.Equals(exactReference) ||
                    !typedPreparation.IsOriginalSourceLifetimeCurrent() ||
                    !custody.IsSourceLifetimeCurrent())
                    return false;
                byte[] custodyDigest = custody.GetNativeDataDigest();
                return custodyDigest != null && custodyDigest.Length == nativeDigest.Length &&
                    BytesEqual(custodyDigest, nativeDigest);
            }

            bool FullCurrent()
            {
                try
                {
                    return EntryRootsCurrent() && exactMaterialization.IsCurrent() &&
                        EntryRootsCurrent() && exactMaterialization.IsPassiveCurrent() &&
                        EntryRootsCurrent() && ExactSourceCurrent();
                }
                catch { return false; }
            }

#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            BeforeReceivedNativeEntryPreparationForTest?.Invoke();
#endif

            if (!EntryRootsCurrent() || !FullCurrent())
            {
                error = "The received typed character source changed before preparation.";
                return false;
            }
            if (!IsEnabled() || !EnsureRecordManifestCoverage() || !FullCurrent())
            {
                error = "The received Steam-ID character preparation lost its session or field coverage.";
                return false;
            }

            SteamIdCharacterHandle characterHandle;
            CharacterHandleFailure handleFailure;
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out characterHandle, out handleFailure) ||
                characterHandle == null || characterHandle.SteamId != actorSteamId ||
                !FullCurrent())
            {
                error = "The received checkpoint has no current local Steam-ID character owner.";
                return false;
            }

            CharacterHandleContinuation characterContinuation;
            if (!SteamIdCharacterResolver.TryCapture(characterHandle,
                    out characterContinuation, out handleFailure) ||
                characterContinuation == null ||
                characterContinuation.SessionGeneration != entryResolverGeneration ||
                !FullCurrent() ||
                !SteamIdCharacterResolver.TryResume(characterContinuation,
                    out SteamIdCharacterHandle resumedHandle, out handleFailure) ||
                !ReferenceEquals(resumedHandle, characterHandle) || !FullCurrent())
            {
                error = "The local Steam-ID character session changed during received preparation.";
                return false;
            }

            WorldGameObject playerBeforeLoad = entryPlayer;
            if (SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    characterHandle, out WorldGameObject resolvedPlayer,
                    out CharacterHandleFailure playerFailure))
            {
                if (!ReferenceEquals(resolvedPlayer, entryPlayer) || !FullCurrent())
                {
                    error = "The prior local player changed while resolving the received character target.";
                    return false;
                }
                playerBeforeLoad = resolvedPlayer;
            }
            else if (playerFailure != CharacterHandleFailure.LiveCharacterUnavailable ||
                     !FullCurrent())
            {
                error = "The local Steam-ID character target changed during received preparation.";
                return false;
            }

            if (!custody.TryGetCharacter(actorSteamId,
                    out TypedCheckpointCharacter selectedCharacter) ||
                selectedCharacter == null ||
                selectedCharacter.Descriptor == null ||
                selectedCharacter.Frame == null ||
                selectedCharacter.Position == null ||
                !selectedCharacter.HasExactFormat18Body ||
                !custody.SelectedManifest.TryGetCharacter(actorSteamId,
                    out CheckpointCharacterReference manifestCharacter) ||
                !selectedCharacter.Descriptor.Equals(manifestCharacter) ||
                selectedCharacter.Descriptor.SteamId != actorSteamId ||
                selectedCharacter.Frame.SteamId != actorSteamId ||
                selectedCharacter.Frame.CharacterRevision !=
                    selectedCharacter.Descriptor.Revision ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(selectedCharacter.Frame.ProfileFormatVersion) ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                    selectedCharacter.Frame.EncodingVersion) ||
                selectedCharacter.Position.SteamId != actorSteamId ||
                selectedCharacter.Descriptor.State == null ||
                !selectedCharacter.Frame.TryGetBlobReference(
                    out CheckpointBlobReference frameDescriptor, out _) ||
                !selectedCharacter.Descriptor.State.Equals(frameDescriptor))
            {
                error = "The selected received checkpoint has no exact format-18 capsule for the local Steam-ID owner.";
                return false;
            }

            bool foundPosition = false;
            for (int i = 0; i < custody.Positions.PlayerCount; i++)
            {
                CheckpointCharacterPosition position = custody.Positions.GetPlayer(i);
                if (position == null || position.SteamId != actorSteamId) continue;
                foundPosition = position.IsHost == selectedCharacter.Position.IsHost &&
                    position.X == selectedCharacter.Position.X &&
                    position.Y == selectedCharacter.Position.Y &&
                    position.Z == selectedCharacter.Position.Z;
                break;
            }
            if (!foundPosition || !FullCurrent())
            {
                error = "The received character position does not match its selected checkpoint row.";
                return false;
            }

            byte[] exactCapsuleBytes = selectedCharacter.GetEncodedBytes();
            if (exactCapsuleBytes == null || exactCapsuleBytes.Length == 0 ||
                (ulong)exactCapsuleBytes.Length != selectedCharacter.Descriptor.State.ByteLength ||
                !selectedCharacter.Frame.TryGetBlobReference(
                    out CheckpointBlobReference exactCapsuleDescriptor, out _) ||
                !exactCapsuleDescriptor.Equals(selectedCharacter.Descriptor.State) ||
                !FullCurrent())
            {
                error = "The received Steam-ID capsule bytes do not match the selected manifest row.";
                return false;
            }

            bool CapsuleCurrent() => FullCurrent() &&
                custody.IsSourceLifetimeCurrent() &&
                ReferenceEquals(custody.SelectedReference, exactReference) &&
                ReferenceEquals(custody.SelectedManifest, typedPreparation.Manifest) &&
                ReferenceEquals(custody.NativeMetadataEvidence, exactEvidence);

            CampaignCharacterRecordFailure parseFailure =
                CampaignCharacterRecordFailure.InvalidProfileBody;
            bool typedReturnAdmitted = false;
            JoinerProfile typedReturnProfile = null;
            string typedReturnRefusal = string.Empty;
            if (mode != ReturningEntryMode.Capsule)
            {
                returningEntryMode = mode;
                returningEntryProbe = probe;
                try
                {
                    TryAdmitTypedReturningEntry(exactMaterialization, characterHandle,
                        characterContinuation, worldSeed, exactCapsuleBytes,
                        exactReference,
                        CapsuleCurrent, ref typedReturnAdmitted, ref typedReturnProfile,
                        ref typedReturnRefusal);
                }
                finally
                {
                    returningEntryMode = ReturningEntryMode.SinglePhase;
                    returningEntryProbe = null;
                }
            }
            if (mode == ReturningEntryMode.Probe)
            {
                // Phase A ends here, before any destructive call, field write or
                // verified-head write. The caller reads probe.Candidate: true means
                // the candidate waits for the host's decision; false means the
                // caller runs the Capsule phase at once.
                return false;
            }
            JoinerProfile admittedProfile;
            bool parsedCapsule;
            if (typedReturnAdmitted && typedReturnProfile != null)
            {
                admittedProfile = typedReturnProfile;
                parsedCapsule = true;
            }
            else
            {
                parsedCapsule = JoinerProfile.TryDeserializeCheckpointCharacter(
                    exactCapsuleBytes, actorSteamId, CapsuleCurrent,
                    out admittedProfile, out parseFailure);
            }
            if (!parsedCapsule ||
                admittedProfile == null ||
                admittedProfile.SourceCapsuleCustody == null ||
                admittedProfile.CapsuleCharacterSteamId != actorSteamId ||
                admittedProfile.SourceCapsuleCustody.OwnerSteamId != actorSteamId ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                    admittedProfile.SourceCapsuleCustody.EncodingVersion) ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(admittedProfile.SourceCapsuleCustody.ProfileFormatVersion) ||
                !admittedProfile.IsBoundToCharacter(characterHandle) ||
                !admittedProfile.TryGetCheckpointPosition(
                    out float capsuleX, out float capsuleY, out float capsuleZ) ||
                capsuleX != selectedCharacter.Position.X ||
                capsuleY != selectedCharacter.Position.Y ||
                capsuleZ != selectedCharacter.Position.Z ||
                !TypedCheckpointBytesEqual(
                    admittedProfile.SourceCapsuleCustody.GetEncodedBytes(),
                    exactCapsuleBytes) ||
                !CapsuleCurrent())
            {
                error = "The exact received Steam-ID capsule could not be admitted" +
                    (parseFailure == CampaignCharacterRecordFailure.None
                        ? "."
                        : " (" + parseFailure + ").");
                return false;
            }

            // The typed entry installs this exact record. Carry its verified
            // committed head into the next save so the next ordinary return has
            // a recorded claim even when the local claim was absent/refused.
            if (TryCreateCampaignHead(exactReference,
                    out CampaignHeadReference receivedHead) &&
                TryDescribeVerifiedSource(admittedProfile.SourceCapsuleCustody,
                    out ulong receivedRevision, out byte[] receivedDigest))
                RememberVerifiedCampaignHead(receivedHead, receivedRevision,
                    receivedDigest);
            else
                ClearVerifiedCampaignHead();

            string nativeHash = BitConverter.ToString(nativeDigest)
                .Replace("-", string.Empty).ToLowerInvariant();
            if (nativeHash.Length != 64 || !FullCurrent())
            {
                error = "The received checkpoint native identity is incomplete.";
                return false;
            }

            if (!TryStopPreviousCharacterRestore(out error) ||
                !EntryRootsCurrent(restoreStopped: true) ||
                !exactMaterialization.IsCurrent() ||
                !EntryRootsCurrent(restoreStopped: true) ||
                !exactMaterialization.IsPassiveCurrent() ||
                !EntryRootsCurrent(restoreStopped: true))
            {
                if (string.IsNullOrEmpty(error))
                    error = "The previous character restore changed during received preparation.";
                return false;
            }

            if (!MixedCharacterLiveCustody.RetireExactForContinuation(
                    entryContinuation, entryMixedPending, entryMixedActive))
            {
                error = "The prior mixed-character custody changed while preparing the received character.";
                return false;
            }
            if (!EntryRootsCurrent(restoreStopped: true) || !exactMaterialization.IsCurrent() ||
                !EntryRootsCurrent(restoreStopped: true) || !exactMaterialization.IsPassiveCurrent() ||
                !EntryRootsCurrent(restoreStopped: true) || !ExactSourceCurrent() ||
                !EntryRootsCurrent(restoreStopped: true))
            {
                error = "The received character source changed while retiring the previous restore.";
                return false;
            }

            var createdAttempt = new object();
            preparedCharacterLoadAttempt = createdAttempt;
            activeRestoreContinuation = null;
            activeSourceCapsuleCustody = admittedProfile.SourceCapsuleCustody;
            if (TryCreateCampaignHead(exactReference,
                    out CampaignHeadReference entryHead) &&
                TryDescribeVerifiedSource(admittedProfile.SourceCapsuleCustody,
                    out ulong entryRevision, out byte[] entryDigest))
                RememberVerifiedCampaignHead(entryHead, entryRevision, entryDigest);
            else
                ClearVerifiedCampaignHead();
            activeSaveHash = nativeHash;
            activeWorldSeed = worldSeed;
            appliedThisSession = false;
            rejectedPreparedLoad = false;
            pendingLoadProfile = admittedProfile;
            storedIdentificationColor = null;
            pendingCharacterHandle = characterHandle;
            pendingCharacterContinuation = characterContinuation;
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = false;

            bool CreatedAttemptIdentityCurrent() =>
                ReferenceEquals(Instance, this) &&
                ReferenceEquals(createdAttempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(characterContinuation, pendingCharacterContinuation) &&
                ReferenceEquals(characterHandle, pendingCharacterHandle) &&
                ReferenceEquals(admittedProfile, pendingLoadProfile) &&
                ReferenceEquals(admittedProfile.SourceCapsuleCustody,
                    activeSourceCapsuleCustody) &&
                string.Equals(nativeHash, activeSaveHash, StringComparison.Ordinal) &&
                activeWorldSeed == worldSeed && !rejectedPreparedLoad &&
                !pendingProfileInstalledBeforeSpawn && !nativeNewGameCharacterArmed &&
                SteamIdCharacterResolver.SessionGeneration == entryResolverGeneration &&
                SteamIdCharacterResolver.IsSessionActive &&
                ReferenceEquals(entryGame, MainGame.me) &&
                ReferenceEquals(entrySave, entryGame?.save) &&
                ReferenceEquals(entryWorldRoot, entryGame?.world_root) &&
                ReferenceEquals(entrySlot, entryGame?.save_slot) &&
                ReferenceEquals(entryPlayer, entryGame?.player) &&
                ReferenceEquals(entryPlayerItem, entryPlayer?.data) &&
                ReferenceEquals(entryPlayerParameters, entryPlayerItem?.GetParams()) &&
                ReferenceEquals(entryLobby, SteamLobbyManager.Instance) &&
                entryLobbyId == (entryLobby?.CurrentLobbyID.m_SteamID ?? 0UL) &&
                entryInLobby == (entryLobby?.IsInLobby == true) &&
                ReferenceEquals(entryOnline, OnlineCoopManager.Instance) &&
                entryOnlineEnabled == (entryOnline?.IsOnlineCoopEnabled == true) &&
                entryOnlineHost == (entryOnline?.IsHost == true);

            bool CreatedAttemptCurrent() =>
                CreatedAttemptIdentityCurrent() &&
                exactMaterialization.IsPassiveCurrent() &&
                CreatedAttemptIdentityCurrent() &&
                ExactSourceCurrent() &&
                CreatedAttemptIdentityCurrent();

            bool Started() => CreatedAttemptCurrent() &&
                exactMaterialization.IsCurrent() && CreatedAttemptCurrent() &&
                exactMaterialization.IsPassiveCurrent() &&
                OwnsPreparedCharacterLoad(characterContinuation, createdAttempt);

            if (!CreatedAttemptCurrent())
            {
                if (CreatedAttemptIdentityCurrent())
                {
                    rejectedPreparedLoad = true;
                    leftAttempt = createdAttempt;
                    leftPreparation = characterContinuation;
                }
                error = "The received character preparation was replaced before its restore could start.";
                return false;
            }

            bool started;
            try
            {
                started = TryStartPreparedCharacterRestore(playerBeforeLoad,
                    characterContinuation, out error);
            }
            catch (Exception ex)
            {
                started = false;
                error = "The received Steam-ID character restore could not start: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
            }

            if (!started || !Started())
            {
                if (CreatedAttemptIdentityCurrent() &&
                    ReferenceEquals(characterContinuation, pendingCharacterContinuation))
                {
                    rejectedPreparedLoad = true;
                    leftAttempt = createdAttempt;
                    leftPreparation = characterContinuation;
                }
                if (string.IsNullOrEmpty(error))
                    error = "The received Steam-ID character restore could not start for its exact owner.";
                return false;
            }

            preparation = characterContinuation;
            preparationAttempt = createdAttempt;
            return true;
        }

    }
}
