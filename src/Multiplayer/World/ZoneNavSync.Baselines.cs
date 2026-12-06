using System;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum ZoneNavBaselineApplyResult { Rejected, Applied, Stale }

    public partial class ZoneNavSync
    {
        private sealed class ReceiverBaselineLifetime
        {
            internal ZoneNavSnapshotState Native;
            internal ZoneSnapshotContext Context;
            internal bool IsCurrent() => Context.IsCurrent() && Native.IsLifetimeCurrent();
        }

        private ReceiverBaselineLifetime receiverBaselineLifetime;

        // Historical installation evidence survives normal discoveries and point
        // activation, not replacement of the captured owners, registry identities
        // or receiver/session lifetime. This getter never performs live queries.
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                if (receiverBaselineLifetime != null && !receiverBaselineLifetime.IsCurrent())
                    receiverBaselineLifetime = null;
                return receiverBaselineLifetime;
            }
        }

        private ReceiverBaselineLifetime PrepareReceiverBaselineLifetime(ZoneNavSnapshotState native,
            ZoneSnapshotContext context) => ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime ??
                new ReceiverBaselineLifetime { Native = native, Context = context };

        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneSnapshot ||
                handlingZoneEvent || dispatchingZoneEvent || !IsStateReceiverReady || !IsHost || GlobalRemoteApplyActive ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(0))
                return false;
            capturingZoneSnapshot = true;
            try
            {
                if (!TryCaptureNativeZoneSnapshot(out var native) ||
                    !TryCaptureZoneContext(true, out var context) || !native.IsStillCurrent()) return false;
                uint sequence = context.Sequences.NextSequence;
                var source = native.Snapshot;
                if (sequence == uint.MaxValue || !ZoneNavSnapshotCodec.TryCreate(sequence, source.KnownZones,
                        source.LayoutHash, source.Points, source.TeleportLocked, source.TeleportLockParam, source.WorldZones, out var numbered) ||
                    !ZoneNavSnapshotCodec.TryEncode(numbered, out var body) ||
                    !ZoneNavMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var frozen)) return false;
                var lifetime = PrepareReceiverBaselineLifetime(native, context);
                if (!context.IsCurrent(true) || !isStillReady() || !context.IsCurrent() ||
                    !native.IsStillCurrent() || !context.IsCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !context.Sequences.TryReserve(sequence)) return false;
                NextSequence = context.Sequences.NextSequence;
                receiverBaselineLifetime = lifetime;
                payload = frozen;
                return true;
            }
            catch (Exception ex)
            {
                WarnZoneSnapshot("Zone/navigation receiver baseline capture deferred: " + ex.Message);
                return false;
            }
            finally { capturingZoneSnapshot = false; }
        }

        internal ZoneNavBaselineApplyResult ApplyReceiverBaseline(byte[] payload, CSteamID sender, Func<bool> isStillReady)
        {
            if (isStillReady == null || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                !ZoneNavMessageCodec.TryDecode(payload, out var message) || message.Subtype != SubFullSync)
                return ZoneNavBaselineApplyResult.Rejected;
            return ApplyFullSnapshotPayload(sender, message, isStillReady);
        }
    }
}
