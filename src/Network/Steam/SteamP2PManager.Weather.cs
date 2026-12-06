using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        public bool BroadcastWeatherSync(byte[] payload, Func<bool> isStillCurrent = null)
        {
            if (payload == null || payload.Length < WeatherSnapshotCodec.MinimumPayloadBytes ||
                payload.Length > WeatherSnapshotCodec.MaxPayloadBytes ||
                !TryGetStateReceiverSession(out var session) ||
                session.Role != ActorOperationSessionRole.Host) return false;
            using (var writer = new MsgWriter(Op.WeatherSync, payload.Length + 5))
            {
                writer.WriteBytes(payload);
                try { if (isStillCurrent != null && !isStillCurrent()) return false; }
                catch (Exception) { return false; }
                if (!IsStateReceiverSessionBound(session)) return false;
                bool accepted = TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable);
                return accepted && IsStateReceiverSessionBound(session);
            }
        }

        private void HandleWeatherSyncMessage(CSteamID sender, ref MsgReader reader)
        {
            var receiver = WeatherSync.Instance;
            if (reader.Op != Op.WeatherSync || receiver == null ||
                !receiver.CanReceiveFrom(sender) || !ReferenceEquals(receiver, WeatherSync.Instance) ||
                reader.Remaining < sizeof(int)) return;
            int length = reader.ReadInt32();
            // Check the complete declared body before allocating it. No legacy
            // version, prefix-only body or trailing data reaches the adapter.
            if (length < WeatherSnapshotCodec.MinimumPayloadBytes ||
                length > WeatherSnapshotCodec.MaxPayloadBytes || length != reader.Remaining) return;
            byte[] payload = reader.ReadRawBytes(length);
            var handlers = OnWeatherSyncReceived;
            if (handlers == null) return;
            foreach (Action<CSteamID, byte[]> handler in handlers.GetInvocationList())
            {
                if (!ReferenceEquals(receiver, WeatherSync.Instance) || !receiver.CanReceiveFrom(sender) ||
                    !ReferenceEquals(receiver, WeatherSync.Instance)) return;
                handler(sender, payload);
            }
        }
    }
}
