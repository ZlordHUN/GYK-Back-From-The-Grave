using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum WeatherBaselineApplyResult { Rejected, Applied, Stale }

    public partial class WeatherSync
    {
        private sealed class ReceiverBaselineLifetime
        {
            internal WeatherSnapshotState Native;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal object Cycle, Subscription;
        }

        private ReceiverBaselineLifetime receiverBaselineLifetime;

        // Historical installation evidence survives normal time/weather/context
        // evolution, but never a replaced receiver/native/session lifetime.
        // This getter performs no capture, asset loading or Steam identity query.
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                var lifetime = receiverBaselineLifetime;
                if (lifetime != null && (!IsPresentationCycleCurrent(lifetime.Cycle, lifetime.Subscription) ||
                    !lifetime.Native.IsNativeLifetimeCurrent() ||
                    !HasPassiveAuthority(lifetime.Session, lifetime.Transport, requireSequenceBinding: false)))
                    receiverBaselineLifetime = null;
                return receiverBaselineLifetime;
            }
        }

        private void RetainReceiverBaselineLifetime(WeatherSnapshotState capture, ActorOperationSessionBinding session,
            SteamP2PManager transport, object cycle, object subscription)
        {
            if (ReceiverBaselineLifetimeToken != null) return;
            receiverBaselineLifetime = new ReceiverBaselineLifetime
            { Native = capture, Session = session, Transport = transport, Cycle = cycle, Subscription = subscription };
        }

        /// <summary>Freeze one full weather offer; the caller owns targeted delivery and exact-byte retries.</summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || sendingSnapshot || applyingSnapshot || !IsStateReceiverReady ||
                !MainGame.game_started || SyncBehaviour.GlobalRemoteApplyActive) return false;
            sendingSnapshot = true;
            object cycle = presentationCycle, subscription = receiverSubscriptionCycle;
            try
            {
                // As with periodic sends, freeze native inputs before any
                // callback-capable identity or caller-readiness work.
                if (!WeatherSnapshotState.TryCapture(out var capture) ||
                    !TryGetSession(ActorOperationSessionRole.Host, out var binding)) return false;
                EnsureSequenceBinding(binding);
                var transport = SteamP2PManager.Instance;
                if (lastSentSequence == ulong.MaxValue || !isStillReady() || !capture.IsStillCurrent() ||
                    !HasPassiveAuthority(binding, transport) || !IsPresentationCycleCurrent(cycle, subscription) ||
                    !WeatherSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        lastSentSequence + 1, capture.Snapshot, out var frozen) ||
                    !IsCurrentSession(binding) || !isStillReady() || !capture.IsStillCurrent() ||
                    !HasPassiveAuthority(binding, transport) || !IsPresentationCycleCurrent(cycle, subscription)) return false;
                // No callbacks separate the reserved cursor, lifetime evidence
                // and publication. Periodic and targeted sends share this cursor.
                lastSentSequence++;
                retainedSentSequence = lastSentSequence;
                RetainReceiverBaselineLifetime(capture, binding, transport, cycle, subscription);
                payload = frozen;
                return true;
            }
            catch (Exception ex) { Warn("Could not capture weather receiver baseline: " + ex.Message); return false; }
            finally { sendingSnapshot = false; }
        }

        // Applied refers to the checked in-memory shared timeline/nature
        // projection. It does not certify skipped local or rendered effects.
        internal WeatherBaselineApplyResult TryApplyReceiverBaseline(CSteamID sender, byte[] payload, Func<bool> isStillReady) =>
            isStillReady == null ? WeatherBaselineApplyResult.Rejected : ApplyWeather(sender, payload, isStillReady);
    }
}
