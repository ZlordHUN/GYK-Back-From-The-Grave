using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        /// <summary>
        /// Entrant: after exact typed admission and before any preparation, the
        /// received checkpoint must be precisely the H2 this entrant was
        /// promised: the announced reference, the EnrollmentComplete purpose of
        /// the announced bootstrap and of this attempt's host over its frozen
        /// roster, a Continue from the announced H1, and this entrant's own
        /// revision-1 capsule byte-equal to the body it uploaded, at the prepare
        /// position. Ordinary rows are not bootstrap rows and pass unchanged.
        /// </summary>
        private static bool TryVerifyBootstrapEntrantH2(
            PendingCheckpointTransferRequest row, TypedCheckpointCustody custody,
            out string refusal)
        {
            refusal = string.Empty;
            INativeBootstrapEntrantH2Binding binding = row?.Request?.Bootstrap;
            if (row != null && binding == null && row.ExpectedReference == null)
                return true;

            refusal = "the received checkpoint was not this entrant's announced H2";
            CheckpointManifest manifest = custody?.SelectedManifest;
            CheckpointBootstrapPurpose purpose = manifest?.BootstrapPurpose;
            WorldEntryLoadAttempt attempt = row?.Attempt;
            if (row == null || binding == null || custody == null || manifest == null ||
                purpose == null || attempt == null || !binding.IsPassiveCurrent() ||
                !ReferenceEquals(binding.Attempt, attempt) || !attempt.IsNewGame ||
                binding.H2Reference == null || binding.H1Reference == null ||
                !binding.H2Reference.Equals(row.ExpectedReference) ||
                custody.SelectedReference == null ||
                !custody.SelectedReference.Equals(binding.H2Reference) ||
                purpose.Phase != CheckpointBootstrapPhase.EnrollmentComplete ||
                purpose.BootstrapId != binding.BootstrapId ||
                purpose.HostSteamId != attempt.HostSteamId ||
                manifest.Lineage == null ||
                manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                manifest.Lineage.Parent == null ||
                !manifest.Lineage.Parent.Equals(binding.H1Reference) ||
                !IsAttemptRoster(purpose, attempt) ||
                custody.CharacterCount != attempt.Roster.Count ||
                custody.SavedHostActorSteamId != attempt.HostSteamId)
                return false;

            refusal = "the received H2 did not contain this entrant's exact uploaded keeper";
            if (!binding.TryGetExpectedLocalCharacter(out byte[] capsule, out float x,
                    out float y, out float z) || capsule == null ||
                !custody.TryGetCharacter(binding.LocalSteamId,
                    out TypedCheckpointCharacter local) || local == null ||
                local.Descriptor == null || local.Descriptor.Revision != 1UL ||
                local.Position == null || local.Position.IsHost ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(local.GetEncodedBytes(),
                    capsule) ||
                !SamePositionBits(local.Position.X, x) ||
                !SamePositionBits(local.Position.Y, y) ||
                !SamePositionBits(local.Position.Z, z))
                return false;

            refusal = string.Empty;
            return binding.IsPassiveCurrent();
        }

        private static bool IsAttemptRoster(CheckpointBootstrapPurpose purpose,
            WorldEntryLoadAttempt attempt)
        {
            if (purpose.AcceptedRosterCount != attempt.Roster.Count) return false;
            var accepted = new ulong[purpose.AcceptedRosterCount];
            var frozen = new ulong[attempt.Roster.Count];
            for (int i = 0; i < accepted.Length; i++)
                accepted[i] = purpose.GetAcceptedRosterMember(i);
            for (int i = 0; i < frozen.Length; i++)
                frozen[i] = attempt.Roster[i];
            Array.Sort(accepted);
            Array.Sort(frozen);
            for (int i = 0; i < accepted.Length; i++)
                if (accepted[i] != frozen[i] || (i > 0 && accepted[i] == accepted[i - 1]))
                    return false;
            return true;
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
