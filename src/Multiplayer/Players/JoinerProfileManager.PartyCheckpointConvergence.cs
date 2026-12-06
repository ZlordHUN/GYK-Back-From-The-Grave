using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Production hook from the exact received-profile install into the portable
    // party convergence bridge. The install has already proved the exact custody,
    // session and owner; this partial only reads those exact objects and records
    // the canonical receipt, with every remote owner's record carried rather than
    // installed here.
    public partial class JoinerProfileManager
    {
        partial void TryRecordReceivedPartyCheckpointLoad(
            TypedCheckpointCustody custody, TypedCheckpointCharacter localCharacter,
            CharacterHandleContinuation preparation, object installAttempt,
            MainGame game, GameSave save, Item target, GameRes parameters,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt worldEntryAttempt,
            Func<bool> installationCurrent, Func<bool> passiveInstallationCurrent,
            Action<object> capturePublicationToken)
        {
            if (preparation == null || installAttempt == null || game == null ||
                save == null || target == null || parameters == null ||
                transport == null || session == null || worldEntryAttempt == null ||
                installationCurrent == null || passiveInstallationCurrent == null ||
                capturePublicationToken == null ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, worldEntryAttempt) ||
                !installationCurrent())
                return;
            OnlineCoopManager coordinator = OnlineCoopManager.Instance;
            if (coordinator != null && coordinator.NoteLocalPartyCheckpointLoad(custody,
                    localCharacter, worldEntryAttempt, session, installationCurrent,
                    passiveInstallationCurrent, out object publicationToken))
                capturePublicationToken(publicationToken);
        }

        partial void TryRevokeReceivedPartyCheckpointLoad(
            TypedCheckpointCustody custody, TypedCheckpointCharacter localCharacter,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt worldEntryAttempt, object publicationToken)
        {
            if (custody == null || localCharacter == null || transport == null ||
                session == null || worldEntryAttempt == null) return;
            OnlineCoopManager.Instance?.RevokeLocalPartyCheckpointLoad(custody,
                localCharacter, worldEntryAttempt, session, publicationToken);
        }
    }
}
