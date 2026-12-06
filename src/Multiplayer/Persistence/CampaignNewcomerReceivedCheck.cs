using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Received-entry check for a newcomer, run after exact typed admission and
    /// before any preparation. The admitted checkpoint must be the continuation
    /// that enrolled this player and contain its new keeper exactly as this
    /// player produced it:
    /// <list type="bullet">
    /// <item>a Continue of exactly the prepare base, at its next revision, whose
    /// mutation receipts record this player's new enrollment over that base;</item>
    /// <item>once the host announced the continuation, exactly that
    /// continuation;</item>
    /// <item>the keeper is at revision 1 and is not the saved host;</item>
    /// <item>its profile body is byte-equal to the body this player uploaded.
    /// The capsule bytes differ by design, because the host seeds the
    /// newcomer's grant receipts;</item>
    /// <item>it sits at the prepare position.</item>
    /// </list>
    /// Content only: it grants no install, selection, or gameplay authority.
    /// </summary>
    internal static class CampaignNewcomerReceivedCheck
    {
        internal static bool TryVerify(TypedCheckpointCustody custody, ulong localSteamId,
            CampaignRevisionReference baseReference, byte[] producedBody, float x, float y,
            float z, CampaignRevisionReference publishedReference, out string refusal)
        {
            refusal = "the received checkpoint did not contain this player's new keeper";
            try
            {
                if (custody == null || localSteamId == 0UL || baseReference == null ||
                    producedBody == null || producedBody.Length == 0)
                    return false;
                CampaignRevisionReference selected = custody.SelectedReference;
                CheckpointManifest manifest = custody.SelectedManifest;
                if (selected == null || manifest?.Lineage == null ||
                    selected.CampaignId != baseReference.CampaignId ||
                    selected.Revision != baseReference.Revision + 1UL ||
                    manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                    manifest.Lineage.Parent == null ||
                    !manifest.Lineage.Parent.Equals(baseReference) ||
                    !RecordsNewEnrollment(custody.MutationReceipts, baseReference,
                        selected.Revision, localSteamId) ||
                    (publishedReference != null && !selected.Equals(publishedReference)))
                {
                    refusal = "the received checkpoint was not the continuation that enrolled this player";
                    return false;
                }
                if (!custody.TryGetCharacter(localSteamId,
                        out TypedCheckpointCharacter local) || local == null ||
                    local.Descriptor == null || local.Descriptor.Revision != 1UL ||
                    local.Frame == null || local.Frame.CharacterRevision != 1UL ||
                    local.Position == null || local.Position.IsHost ||
                    custody.SavedHostActorSteamId == localSteamId ||
                    !BytesEqual(local.Frame.GetProfileBody(), producedBody) ||
                    !SamePositionBits(local.Position.X, x) ||
                    !SamePositionBits(local.Position.Y, y) ||
                    !SamePositionBits(local.Position.Z, z))
                    return false;
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The continuation's closed interval names this player as a new
        // enrollment from nothing to revision 1 over exactly the prepare base.
        private static bool RecordsNewEnrollment(MutationReceipts receipts,
            CampaignRevisionReference baseReference, ulong outerRevision, ulong steamId)
        {
            if (receipts?.BaseHead == null || !receipts.BaseHead.Equals(baseReference) ||
                receipts.OuterRevision != outerRevision)
                return false;
            for (int i = 0; i < receipts.ParticipantCount; i++)
            {
                MutationReceiptParticipantRevision participant = receipts.GetParticipant(i);
                if (participant == null || participant.ActorSteamId != steamId) continue;
                return participant.Kind == MutationReceiptParticipantKind.NewEnrollment &&
                    participant.ExpectedCharacterRevision == 0UL &&
                    participant.ResultingCharacterRevision == 1UL;
            }
            return false;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        // Checkpoint positions store a normalized zero; compare the same way.
        private static bool SamePositionBits(float stored, float expected)
        {
            float normalized = expected == 0f ? 0f : expected;
            return BitConverter.ToInt32(BitConverter.GetBytes(stored), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(normalized), 0);
        }
    }
}
