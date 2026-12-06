using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The host's judgment of the installed-checkpoint receipt a running joiner reports
    /// with its late Prepared frame. A running joiner is served one checkpoint under its
    /// own pair attempt, and the served-receipt ledger holds what that was (served
    /// reference plus the joiner's record digest from the served manifest). The report is
    /// judged against that record for the exact attempt and peer, never against the live
    /// head, which moves on with the running world, and never against another attempt's
    /// entry.
    /// </summary>
    public partial class SteamP2PManager
    {
        partial void JudgeRunningJoinInstalledReceipt(WorldEntryLoadAttempt attempt,
            ulong joiner, WorldEntryInstalledReceipt installed, ref string refusal,
            ref bool judged)
        {
            // Every path below reaches a verdict: either it accepts (refusal stays
            // null) or it names why the receipt was not accepted.
            refusal = JudgeRunningJoinReceipt(attempt, joiner, installed);
            judged = true;
        }

        partial void RetireRunningJoinAttemptRecords(WorldEntryLoadAttempt attempt)
        {
            ServedCheckpointReceiptLedger.RetireAttempt(attempt);
        }

        partial void AnnounceRunningJoinReceiptRefused(ulong joiner)
        {
            string name = null;
            try { name = SteamFriends.GetFriendPersonaName(new CSteamID(joiner)); }
            catch (Exception) { name = null; }
            if (string.IsNullOrEmpty(name)) name = "Player " + joiner;
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + name +
                    " could not join the running game: what they installed does not match the " +
                    "checkpoint the host sent them. They will leave the loading screen after the " +
                    "usual wait. Everyone else keeps playing.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[RunningJoin] Chat line: " + ex.Message);
            }
        }

        /// <summary>
        /// Returns null to accept <paramref name="installed"/>, or the reason it was not
        /// accepted. A raw legacy slot expects "no campaign"; a campaign slot expects exactly
        /// the receipt the host recorded for this attempt and peer; anything else, a missing
        /// or conflicted record included, is refused.
        /// </summary>
        internal static string JudgeRunningJoinReceipt(WorldEntryLoadAttempt attempt,
            ulong joiner, WorldEntryInstalledReceipt installed)
        {
            if (attempt == null)
                return "there is no running-join attempt to check against";
            if (installed == null)
                return "it reported no installed checkpoint";
            if (joiner == 0UL || joiner == attempt.HostSteamId || !attempt.Contains(joiner))
                return "it is not the joiner of this running-join attempt";
            // A running join is never a new game; an empty slot would read as legacy.
            if (attempt.IsNewGame)
                return "a running join cannot start a new game";

            WorldEntryInstalledReceipt expected;
            switch (ClassifyCheckpointSlot(attempt.SaveSlotName))
            {
                case CheckpointSlotMarker.Legacy:
                    // A raw save has no campaign to install; its joiner reports none.
                    expected = WorldEntryInstalledReceipt.NoCampaign;
                    break;
                case CheckpointSlotMarker.Modern:
                    switch (ServedCheckpointReceiptLedger.TryGet(attempt, joiner, out expected))
                    {
                        case ServedCheckpointReceiptLookup.Found:
                            break;
                        case ServedCheckpointReceiptLookup.Conflicted:
                            return "the host served it two different checkpoints under this join";
                        default:
                            return "the host has no record of the checkpoint it served it";
                    }
                    break;
                default:
                    return "the save slot name is not a usable campaign slot";
            }

            WorldEntryReceiptMismatch mismatch = WorldEntryReceiptCheck.Compare(expected, installed);
            if (mismatch == WorldEntryReceiptMismatch.None) return null;
            return "it " + WorldEntryReceiptCheck.Describe(mismatch) + " (reported " +
                installed.Describe() + ", the host served " + expected.Describe() + ")";
        }
    }
}
