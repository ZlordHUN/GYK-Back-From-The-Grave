using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        /// <summary>
        /// Captures the exact currently promoted own-install enrollment for a
        /// passive checkpoint transfer. This intentionally ignores the old
        /// startup cycle and current pair attempt; the enclosing active-world
        /// source check separately pins the original source and generation.
        /// </summary>
        internal bool TryGetActiveNativeStartupEnrollmentForCheckpointTransfer(
            out JoinerProfileManager owner, out object receipt,
            out object enrollment)
        {
            owner = null;
            receipt = null;
            enrollment = null;
            NativeStartupEnrollmentBinding binding = activeNativeStartupEnrollment;
            if (binding == null || binding.Owner == null || binding.Receipt == null ||
                binding.Enrollment == null ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ActiveCampaignEnrollmentCoordinator.IsCurrent(binding.Enrollment,
                    binding.Owner, binding.Receipt)) return false;

            // IsCurrent crosses Steam/session callbacks. Close over the exact
            // persistent binding and its callback-free promoted-source facts.
            if (!ReferenceEquals(activeNativeStartupEnrollment, binding) ||
                !ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                    binding.Enrollment, binding.Owner, binding.Receipt,
                    allowCompletedReceipt: true) ||
                !ReferenceEquals(activeNativeStartupEnrollment, binding) ||
                !ReferenceEquals(GameLoadSync.Instance, this)) return false;

            owner = binding.Owner;
            receipt = binding.Receipt;
            enrollment = binding.Enrollment;
            return true;
        }
    }
}
