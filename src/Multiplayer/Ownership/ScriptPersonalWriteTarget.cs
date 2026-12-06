using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// What a personal script write may do. A personal kind (a catalog row that
    /// writes the local player and changes that character) reads "the player" from
    /// the local peer today. Under a script scope it must write the initiator's
    /// character instead, and only while the initiator, session epoch and world
    /// are the ones the scope was authorized for. Outside a scope nothing changes:
    /// the caller keeps its existing behaviour.
    /// </summary>
    internal enum ScriptPersonalWriteOutcome : byte
    {
        None = 0,

        /// <summary>No scope. The caller keeps its existing local-player behaviour.</summary>
        Unscoped = 1,

        /// <summary>Scoped and current. The write targets the initiator's character.</summary>
        Initiator = 2,

        /// <summary>The row is not a personal write kind. Refused.</summary>
        RefusedKind = 3,

        /// <summary>The scope was closed. Refused.</summary>
        RefusedScopeClosed = 4,

        /// <summary>The initiator, epoch or world changed since the scope opened. Refused.</summary>
        RefusedStale = 5
    }

    internal static class ScriptPersonalWriteTarget
    {
        /// <summary>
        /// True for a row that writes character state through the local player:
        /// the personal kinds Flow_PlayerEnable, Flow_SetPlayerParam and the rest
        /// the inventory names. Other rows are not routed through this helper.
        /// </summary>
        internal static bool IsPersonalWriteKind(ScriptEffectRule rule)
        {
            return rule != null &&
                rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite &&
                rule.Has(ScriptEffects.CharacterMutation);
        }

        /// <summary>
        /// Decides who a personal write under <paramref name="scope"/> targets. The
        /// target is always the scope's initiator, never the local player, so a
        /// host that runs a member's script writes the member's character. The
        /// authority snapshot is read now, and every value must still match the
        /// scope: session epoch, world generation and the initiator's admission.
        /// </summary>
        internal static ScriptPersonalWriteOutcome Resolve(
            ScriptEffectRule rule,
            ScriptOperationScope scope,
            ScriptAuthoritySnapshot authority,
            out ulong targetSteamId)
        {
            targetSteamId = 0UL;
            if (!IsPersonalWriteKind(rule))
                return ScriptPersonalWriteOutcome.RefusedKind;
            if (scope == null)
                return ScriptPersonalWriteOutcome.Unscoped;
            if (!scope.IsOpen)
                return ScriptPersonalWriteOutcome.RefusedScopeClosed;
            if (scope.ActorSteamId == 0UL || scope.ActorAdmissionGeneration == 0UL ||
                authority.SessionEpoch != scope.SessionEpoch ||
                authority.WorldGeneration != scope.WorldGeneration ||
                authority.GetAdmissionGeneration(scope.ActorSteamId) != scope.ActorAdmissionGeneration)
            {
                return ScriptPersonalWriteOutcome.RefusedStale;
            }

            targetSteamId = scope.ActorSteamId;
            return ScriptPersonalWriteOutcome.Initiator;
        }
    }
}
