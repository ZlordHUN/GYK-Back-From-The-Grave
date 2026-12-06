using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Kept apart from CampaignRecordsRuntime.cs so the source-linked harnesses
    // that compile that file need none of the members used here.
    internal static partial class CampaignRecordsRuntime
    {
        /// <summary>
        /// Diagnostics only, after a protective append found no current store:
        /// the first step of the store check that does not hold now, in the
        /// order the check takes them.
        /// </summary>
        static partial void DescribeHostStoreRefusal(ref string reason)
        {
            reason = DescribeCurrentStore();
        }

        private static string DescribeCurrentStore()
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                MainGame game = MainGame.me;
                if (transport == null || session == null) return "no world-entry session";
                if (session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId)
                    return "this player is not the session's host";
                if (transport.ActiveWorldGenerationId == 0UL) return "no active world generation";
                if (!transport.IsCurrentWorldEntryAdmissionSession(session)) return "the world-entry session is not current";
                SaveSlotData slot = game?.save_slot;
                string name = slot?.filename_no_extension;
                if (string.IsNullOrWhiteSpace(name)) return "no save slot";
                if (SteamP2PManager.ClassifyCheckpointSlot(name) != SteamP2PManager.CheckpointSlotMarker.Modern ||
                    !SteamP2PManager.TryGetCheckpointCampaignId(name, out Guid expectedCampaignId))
                    return "the save slot '" + name + "' is not a campaign slot";
                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot,
                        PlatformSpecific.GetSaveFolder(), out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt == null || receipt.Record == null)
                    return "the save slot '" + name + "' has no readable materialization receipt";
                if (receipt.CampaignId != expectedCampaignId) return "the slot's receipt names another campaign";
                var binding = new CampaignRecordsBinding(receipt.CampaignId, session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId, session.Epoch,
                    transport.ActiveWorldGenerationId);
                if (!CampaignRecordsBinder.IsBoundTo(binding))
                    return "the records are bound to another world or session (now generation " +
                        binding.WorldGenerationId + ", epoch " + binding.Epoch + ")";
                CampaignOperationBindingStatus status = ActiveCampaignEnrollmentCoordinator
                    .TryCaptureSessionHeadBinding(transport, session, out CampaignOperationBinding head);
                if (status != CampaignOperationBindingStatus.Bound || head?.AdmittedHead == null)
                    return "the session's campaign head is " + status + " (" +
                        ActiveCampaignEnrollmentCoordinator.LastHeadReadRefusal + ")";
                if (head.AdmittedHead.CampaignId != receipt.CampaignId)
                    return "the session's campaign head names another campaign";
                if (!head.IsPassiveCurrent()) return "the session's campaign head binding is not current";
                return "the store check changed while it was read";
            }
            catch (Exception ex)
            {
                return "the store check failed: " + ex.GetType().Name;
            }
        }
    }
}
