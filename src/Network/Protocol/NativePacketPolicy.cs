namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Native snapshot lanes that remain valid after the reliable transport is
    /// negotiated. Steam does not report a packet's original send mode on receive.
    /// Membership, compatibility, and payload validation remain the caller's job.
    /// </summary>
    internal static class NativePacketPolicy
    {
        internal static bool IsUnreliable(byte[] data, int length, bool isBuildingPreview = false)
        {
            if (data == null || length < 1 || length > data.Length)
                return false;

            Op op = (Op)data[0];
            if (op != Op.IntroSkipState)
                return IsUnreliable(op, isBuildingPreview);

            // Only hold-progress snapshots use native datagrams. Requests and
            // host ownership grants/releases must retain reliable admission.
            // Check the complete fixed frame before granting this exception;
            // the intro receiver still checks the sender and active attempt.
            const int ProgressFrameBytes = 1 + 1 + sizeof(ulong) + sizeof(uint) + sizeof(float);
            if (length != ProgressFrameBytes)
                return false;

            var reader = new MsgReader(data, length);
            if ((IntroSkipPhase)reader.ReadByte() != IntroSkipPhase.Progress ||
                reader.ReadUInt64() == 0UL || reader.ReadUInt32() == 0U)
                return false;

            float progress = reader.ReadFloat();
            return !float.IsNaN(progress) && !float.IsInfinity(progress) &&
                   progress >= 0f && progress <= 1f;
        }

        internal static bool IsUnreliable(Op op, bool isBuildingPreview = false)
        {
            switch (op)
            {
                case Op.Ping:
                case Op.Pong:
                case Op.PeerHealthProbe:
                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerVisualSync:
                case Op.TimeSync:
                case Op.WorldEntryBarrier:
                case Op.WorkIndicatorSync:
                case Op.WGOTransformSync:
                case Op.NpcVisualSync:
                case Op.FishingPresentation:
                    return true;
                case Op.SpawnSync:
                    return isBuildingPreview;
                default:
                    return false;
            }
        }
    }
}
