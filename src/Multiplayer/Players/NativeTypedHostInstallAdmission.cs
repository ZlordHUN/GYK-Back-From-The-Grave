using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Read-only view used by the typed restore boundary while a host's exact
    /// startup entry is installing its own character. Production invariant:
    /// the private native startup admission is its only implementation; this
    /// read-only view carries no minting or activation capability.
    /// </summary>
    internal interface INativeTypedHostInstallAdmission
    {
        bool IsCurrentForPendingInstall(TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody, GameSave exactSave,
            SteamIdCharacterHandle localCharacter);
    }
}
