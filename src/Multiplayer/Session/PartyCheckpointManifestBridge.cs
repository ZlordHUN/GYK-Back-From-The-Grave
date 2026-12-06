using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Production-only bridge from an admitted checkpoint manifest to the portable
    /// full-party transaction. It derives the canonical removal history from the
    /// same retained table and active roster both ends hold, and builds one exact
    /// receipt for the local owner (installed) or a carried host expectation.
    /// </summary>
    internal static class PartyCheckpointManifestBridge
    {
        internal static bool TryBuildCanonicalRemovals(CheckpointManifest manifest,
            ulong headRevision,
            out KeyValuePair<ulong, ulong>[] canonicalRemovals)
        {
            canonicalRemovals = null;
            if (manifest == null || headRevision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(manifest.ActivePlayerCount))
                return false;
            var active = new ulong[manifest.ActivePlayerCount];
            for (int index = 0; index < active.Length; index++)
            {
                active[index] = manifest.GetActivePlayer(index);
                if (active[index] == 0UL) return false;
                if (index > 0 && active[index] <= active[index - 1]) return false;
            }
            var retained = new List<PartyCheckpointMember>(manifest.CharacterCount);
            for (int index = 0; index < manifest.CharacterCount; index++)
            {
                CheckpointCharacterReference character = manifest.GetCharacter(index);
                if (character == null ||
                    !PartyCheckpointMember.TryCreate(character.SteamId,
                        character.Revision, character.State.GetHash(),
                        out PartyCheckpointMember member)) return false;
                retained.Add(member);
            }
            return PartyCheckpointConvergenceBridge.TryBuildCanonicalRemovals(
                retained, active, headRevision, out canonicalRemovals);
        }

        internal static bool TryBuildReceiptFromManifest(
            PartyCheckpointConvergenceBinding binding, CheckpointManifest manifest,
            TypedCheckpointCustody custody, bool installLocalRecord,
            out PartyCheckpointLoadReceipt receipt,
            out PartyCheckpointConvergenceRefusal refusal)
        {
            receipt = null;
            refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (binding == null || manifest == null) return false;
            if (!TryCopyManifestMembers(manifest, custody,
                    out List<PartyCheckpointMember> members) ||
                !PartyCheckpointConvergenceBridge.TryBuildCanonicalRemovals(
                    members, binding.CopyRoster(), binding.HeadRevision,
                    out KeyValuePair<ulong, ulong>[] removals))
            {
                refusal = PartyCheckpointConvergenceRefusal.InvalidMember;
                return false;
            }
            return PartyCheckpointConvergenceBridge.TryBuildReceipt(binding, members,
                removals, installLocalRecord, out receipt, out refusal);
        }

        /// <summary>
        /// Build a host receipt using the session's already accepted departure
        /// snapshot. The ordinary client-install path keeps its current manifest
        /// derivation; only an authenticated host transaction supplies this value.
        /// </summary>
        internal static bool TryBuildReceiptFromManifest(
            PartyCheckpointConvergenceBinding binding, CheckpointManifest manifest,
            TypedCheckpointCustody custody, bool installLocalRecord,
            IList<KeyValuePair<ulong, ulong>> canonicalRemovals,
            out PartyCheckpointLoadReceipt receipt,
            out PartyCheckpointConvergenceRefusal refusal)
        {
            receipt = null;
            refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (binding == null || manifest == null || canonicalRemovals == null ||
                !TryCopyManifestMembers(manifest, custody,
                    out List<PartyCheckpointMember> members))
            {
                refusal = PartyCheckpointConvergenceRefusal.InvalidMember;
                return false;
            }
            return PartyCheckpointConvergenceBridge.TryBuildReceipt(binding, members,
                canonicalRemovals, installLocalRecord, out receipt, out refusal);
        }

        internal static bool TryCopyManifestMembers(CheckpointManifest manifest,
            TypedCheckpointCustody custody,
            out List<PartyCheckpointMember> members)
        {
            members = null;
            if (manifest == null || manifest.CharacterCount < 1) return false;
            var copy = new List<PartyCheckpointMember>(manifest.CharacterCount);
            for (int index = 0; index < manifest.CharacterCount; index++)
            {
                CheckpointCharacterReference descriptor = manifest.GetCharacter(index);
                if (descriptor == null || descriptor.State == null) return false;
                if (custody != null)
                {
                    if (!custody.TryGetCharacter(descriptor.SteamId,
                            out TypedCheckpointCharacter typed) ||
                        typed == null || !typed.Descriptor.Equals(descriptor))
                        return false;
                }
                if (!PartyCheckpointMember.TryCreate(descriptor.SteamId,
                        descriptor.Revision, descriptor.State.GetHash(),
                        out PartyCheckpointMember member))
                    return false;
                copy.Add(member);
            }
            members = copy;
            return true;
        }
    }
}
