using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Shared by SnapshotReceive, OperationV3Targets and OperationV3Handlers.
        // It lives in its own partial file so every harness that compiles any
        // caller links the exact helper instead of the whole operation partial
        // or a second definition.
        private static Vector3 ToUnityVector3(
            InventorySnapshotV2Codec.Vector3Value value) =>
            new Vector3(value.X, value.Y, value.Z);
    }
}
