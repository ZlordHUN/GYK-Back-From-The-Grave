namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Shared bound for complete application frames. The world wrapper, RNET
    /// fragmenter, and native reliable queues use the same ceiling.
    /// </summary>
    internal static class WorldApplicationTransportLimits
    {
        internal const int MaxReliableMessageBytes = 8 * 1024 * 1024;

        // ISteamNetworking.SendP2PPacket accepts reliable sends up to 1 MiB.
        // The application queue keeps complete frames up to 8 MiB and emits
        // larger native-route frames as <=256 KiB RNET fragments.
        internal const int MaxNativeReliablePacketBytes = 1024 * 1024;
        internal const int MaxNativeFragmentWireBytes = 256 * 1024;
    }
}
