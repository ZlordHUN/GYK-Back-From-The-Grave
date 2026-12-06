namespace GraveyardKeeperCoop.Patches
{
    // Native probe for the scene-scoped teleport lock (decision 86). A machine is in the scene of a remote
    // initiator only while it is a participant of the selected remote cutscene (the existing join path sets
    // IsParticipating only after a local join). Nothing else counts as participation.
    public static partial class CutsceneSyncPatches
    {
        internal static bool IsScenePartyMemberOf(ulong initiatorSteamId)
        {
            RemoteCutsceneSession session = SelectedRemoteCutscene;
            return session != null &&
                session.SenderID.m_SteamID == initiatorSteamId &&
                session.IsParticipating &&
                IsSelectedRemoteCutsceneCurrent(session);
        }
    }
}
