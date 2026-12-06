using System;
using System.Threading;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Identifies the exact host campaign save installed on this admitted client during native startup.
        /// Its saved achievement history may not be replayed onto the client's platform account.
        /// </summary>
        internal bool IsRemoteNativeStartupReceiptSave(object opaqueReceipt, GameSave save,
            out ActorOperationSessionBinding session)
        {
            session = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !ReferenceEquals(receipt.Entry.Save, save) ||
                !IsNativeStartupReceiptSave(opaqueReceipt, save))
                return false;

            NativeStartupEntryAdmission entry = receipt.Entry;
            ActorOperationSessionBinding actorSession = entry.ActorSession;
            SteamP2PManager transport = entry.Transport;
            if (actorSession == null || actorSession.Role != ActorOperationSessionRole.Client ||
                actorSession.LocalActorSteamId == 0UL ||
                actorSession.LocalActorSteamId == actorSession.HostSteamId ||
                actorSession.LocalActorSteamId != SteamUser.GetSteamID().m_SteamID ||
                entry.WorldEntryAttempt == null ||
                entry.WorldEntryAttempt.SessionEpoch != actorSession.Epoch ||
                !entry.WorldEntryAttempt.MatchesSession(actorSession) ||
                !ReferenceEquals(JoinerProfileManager.Instance, this) ||
                !ReferenceEquals(MainGame.me, entry.Game) ||
                !ReferenceEquals(entry.Game?.save, save) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession, actorSession) ||
                !ReferenceEquals(transport?.ActiveWorldEntryAttempt, entry.WorldEntryAttempt) ||
                !IsNativeStartupReceiptAchievementRepairPhase(opaqueReceipt))
                return false;

            session = actorSession;
            return true;
        }

        /// <summary>
        /// Admits the exact local-host startup receipt only when its selected
        /// typed custody retains imported achievement history owned by a
        /// different Steam account. This evidence is read from the already
        /// admitted immutable character frames; it never follows the mutable
        /// saved-host marker or reopens conversion files.
        /// </summary>
        internal bool IsForeignLegacyOriginNativeStartupReceiptSave(
            object opaqueReceipt, GameSave save,
            out ActorOperationSessionBinding session,
            out CampaignCharacterOwnerHistory originHistory)
        {
            session = null;
            originHistory = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !ReferenceEquals(receipt.Entry.Save, save) ||
                !IsNativeStartupReceiptSave(opaqueReceipt, save) ||
                !IsNativeStartupReceiptAchievementRepairPhase(opaqueReceipt))
                return false;

            NativeStartupEntryAdmission entry = receipt.Entry;
            ActorOperationSessionBinding actorSession = entry.ActorSession;
            SteamP2PManager transport = entry.Transport;
            ulong authenticatedActor = SteamUser.GetSteamID().m_SteamID;
            TypedCheckpointCustody custody = entry.SelectedHead;
            CheckpointManifest manifest = custody?.SelectedManifest;
            if (actorSession == null || actorSession.Role != ActorOperationSessionRole.Host ||
                actorSession.HostSteamId == 0UL ||
                actorSession.LocalActorSteamId != actorSession.HostSteamId ||
                authenticatedActor != actorSession.HostSteamId ||
                entry.LocalActorSteamId != authenticatedActor ||
                entry.WorldEntryAttempt == null ||
                entry.WorldEntryAttempt.SessionEpoch != actorSession.Epoch ||
                !entry.WorldEntryAttempt.MatchesSession(actorSession) ||
                !ReferenceEquals(JoinerProfileManager.Instance, this) ||
                !ReferenceEquals(MainGame.me, entry.Game) ||
                !ReferenceEquals(entry.Game?.save, save) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession, actorSession) ||
                !ReferenceEquals(transport?.ActiveWorldEntryAttempt, entry.WorldEntryAttempt) ||
                !transport.TryGetSessionEpoch(out ulong epoch) || epoch != actorSession.Epoch ||
                custody == null || manifest == null ||
                custody.CharacterCount != manifest.CharacterCount ||
                custody.CharacterCount < 1 ||
                custody.CharacterCount > CheckpointManifest.MaxCharacters ||
                !custody.TryGetCharacter(authenticatedActor,
                    out TypedCheckpointCharacter selectedCharacter) ||
                !ReferenceEquals(selectedCharacter, entry.SelectedCharacter) ||
                selectedCharacter.Descriptor.SteamId != authenticatedActor)
                return false;

            CampaignCharacterOwnerHistory found = null;
            ulong foundCharacter = 0UL;
            for (int i = 0; i < manifest.CharacterCount; i++)
            {
                CheckpointCharacterReference descriptor = manifest.GetCharacter(i);
                if (descriptor == null ||
                    !custody.TryGetCharacter(descriptor.SteamId,
                        out TypedCheckpointCharacter character) ||
                    !ReferenceEquals(character.Descriptor, descriptor) ||
                    character.Frame == null)
                    return false;

                CampaignCharacterOwnerHistory candidate = character.Frame.OwnerHistory;
                if (candidate == null)
                    continue;
                if (candidate.OwnerSteamId != descriptor.SteamId || found != null)
                    return false;
                found = candidate;
                foundCharacter = descriptor.SteamId;
            }

            if (found == null || found.OwnerSteamId == actorSession.HostSteamId ||
                foundCharacter != found.OwnerSteamId ||
                !custody.TryGetCharacter(found.OwnerSteamId,
                    out TypedCheckpointCharacter originCharacter) ||
                !ReferenceEquals(originCharacter.Frame.OwnerHistory, found))
                return false;

            session = actorSession;
            originHistory = found;
            return true;
        }

        /// <summary>
        /// Callback-local revalidation for a scope that already admitted the
        /// exact owner history. It checks only retained references, session
        /// scalars, and the typed custody's source lifetime, so repeated native
        /// achievement callbacks do not reopen the selected checkpoint.
        /// </summary>
        internal bool IsForeignLegacyOriginNativeStartupReceiptEvidenceCurrent(
            object opaqueReceipt, GameSave save,
            ActorOperationSessionBinding expectedSession,
            CampaignCharacterOwnerHistory expectedHistory)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) || expectedHistory == null ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !ReferenceEquals(receipt.Entry.Save, save))
                return false;

            NativeStartupEntryAdmission entry = receipt.Entry;
            ActorOperationSessionBinding actorSession = entry.ActorSession;
            SteamP2PManager transport = entry.Transport;
            TypedCheckpointCustody custody = entry.SelectedHead;
            ulong authenticatedActor = SteamUser.GetSteamID().m_SteamID;
            if (!ReferenceEquals(actorSession, expectedSession) ||
                actorSession?.Role != ActorOperationSessionRole.Host ||
                actorSession.HostSteamId == 0UL ||
                actorSession.LocalActorSteamId != actorSession.HostSteamId ||
                actorSession.HostSteamId == expectedHistory.OwnerSteamId ||
                authenticatedActor != actorSession.HostSteamId ||
                entry.LocalActorSteamId != authenticatedActor ||
                entry.WorldEntryAttempt == null ||
                entry.WorldEntryAttempt.SessionEpoch != actorSession.Epoch ||
                !entry.WorldEntryAttempt.MatchesSession(actorSession) ||
                !ReferenceEquals(JoinerProfileManager.Instance, this) ||
                !ReferenceEquals(MainGame.me, entry.Game) ||
                !ReferenceEquals(entry.Game?.save, save) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession, actorSession) ||
                !ReferenceEquals(transport?.ActiveWorldEntryAttempt, entry.WorldEntryAttempt) ||
                !transport.TryGetSessionEpoch(out ulong epoch) || epoch != actorSession.Epoch ||
                custody == null || !ReferenceEquals(custody.DecodedSave, save) ||
                !ReferenceEquals(custody.SelectedReference, entry.SelectedReference) ||
                !custody.IsSourceLifetimeCurrent() ||
                !IsNativeStartupReceiptAchievementRepairPhasePassive(opaqueReceipt) ||
                !custody.TryGetCharacter(authenticatedActor,
                    out TypedCheckpointCharacter selectedCharacter) ||
                !ReferenceEquals(selectedCharacter, entry.SelectedCharacter) ||
                !custody.TryGetCharacter(expectedHistory.OwnerSteamId,
                    out TypedCheckpointCharacter originCharacter) ||
                !ReferenceEquals(originCharacter.Frame?.OwnerHistory, expectedHistory))
                return false;

            return true;
        }

        /// <summary>
        /// Startup save repair can execute while the exact receipt is still
        /// Prepared, before SpawnPlayer promotes it. Later callback phases use
        /// the existing passive phase fences.
        /// </summary>
        internal bool IsNativeStartupReceiptAchievementRepairPhase(object opaqueReceipt)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this))
                return false;

            NativeStartupReceiptPhase phase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            switch (phase)
            {
                case NativeStartupReceiptPhase.Prepared:
                case NativeStartupReceiptPhase.SpawnStarted:
                    // The caller has already checked IsNativeStartupReceiptSave,
                    // which performs the full entry admission for these phases.
                    return true;
                case NativeStartupReceiptPhase.SpawnPromoted:
                    return IsNativeStartupReceiptPhasePassive(receipt, completed: false);
                case NativeStartupReceiptPhase.TailCompleting:
                    return IsNativeStartupReceiptPhasePassive(receipt, completed: true);
                case NativeStartupReceiptPhase.TailCompleted:
                    return IsCompletedNativeStartupReceipt(receipt);
                default:
                    return false;
            }
        }

        private bool IsNativeStartupReceiptAchievementRepairPhasePassive(object opaqueReceipt)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this))
                return false;

            NativeStartupReceiptPhase phase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            switch (phase)
            {
                case NativeStartupReceiptPhase.Prepared:
                case NativeStartupReceiptPhase.SpawnStarted:
                {
                    NativeStartupEntryAdmission entry = receipt.Entry;
                    return ReferenceEquals(JoinerProfileManager.Instance, this) &&
                        ReferenceEquals(MainGame.me, entry.Game) &&
                        ReferenceEquals(entry.Game?.save, entry.Save) &&
                        ReferenceEquals(entry.Game?.save_slot, entry.Slot) &&
                        ReferenceEquals(entry.Game?.world_root, entry.WorldRoot) &&
                        ReferenceEquals(entry.Slot?.linked_save, entry.Save) &&
                        ReferenceEquals(SteamP2PManager.Instance, entry.Transport) &&
                        ReferenceEquals(entry.Transport?.WorldEntryAdmissionSession,
                            entry.ActorSession) &&
                        ReferenceEquals(entry.Transport?.ActiveWorldEntryAttempt,
                            entry.WorldEntryAttempt) &&
                        entry.WorldEntryAttempt != null &&
                        entry.WorldEntryAttempt.MatchesSession(entry.ActorSession);
                }
                case NativeStartupReceiptPhase.SpawnPromoted:
                    return IsNativeStartupReceiptPhasePassive(opaqueReceipt, completed: false);
                case NativeStartupReceiptPhase.TailCompleting:
                    return IsNativeStartupReceiptPhasePassive(opaqueReceipt, completed: true);
                case NativeStartupReceiptPhase.TailCompleted:
                    return IsCompletedNativeStartupReceipt(receipt);
                default:
                    return false;
            }
        }
    }
}
