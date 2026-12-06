using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The live lanes of the ordinary-death receipt (owner decision 82, D10 default a). The victim
    /// states its receipt before the native penalty and never waits for the answer. The host records
    /// its own death in process. Every receipt is decided by the portable handler and outbox; this file
    /// only binds them to the client sender, the transport tick and the lobby chat lane. Not compiled by
    /// the portable suites: the boundary tests stub <see cref="Submit"/>.
    /// </summary>
    internal static class PlayerDeathReceiptNative
    {
        private static readonly List<PlayerDeathReceiptOutbox> outboxes = new List<PlayerDeathReceiptOutbox>();
        private static ulong restoredReceiptEpoch;
        private static bool receiptsRestored;
        private static int receiptRestoreTick;

        /// <summary>Called by the native death start, before the penalty. Never throws into the death.</summary>
        internal static void Submit(ulong victimSteamId, int deathNumber, int penaltyRed, int penaltyGreen,
            int penaltyBlue, int restoredHp, bool host)
        {
            try
            {
                if (deathNumber < 1 || !PlayerDeathReceiptWire.TryCreateNonce(out ulong nonce))
                {
                    Log("[PlayerDeath] No death receipt: the death number or nonce is not usable.");
                    return;
                }

                var receipt = new PlayerDeathReceipt(victimSteamId, (uint)deathNumber, nonce,
                    penaltyRed, penaltyGreen, penaltyBlue, restoredHp);
                if (host)
                {
                    RecordHostDeath(receipt, SteamUser.GetSteamID().m_SteamID);
                    return;
                }

                // Stored before the penalty's first send, so a restart still resends it (decision CB).
                MemberLocalStateGlue.RecordDeathReceipt(receipt);
                HostCommandClientSender sender = HostCommandClientSender.Current;
                if (sender == null || sender.IsClosed)
                {
                    receiptsRestored = false; // the stored receipt is sent by the next open sender
                    Log("[PlayerDeath] The death receipt was not sent: the host command path is not open.");
                    return;
                }

                var outbox = new PlayerDeathReceiptOutbox(receipt, sender.SessionEpoch, Log);
                outboxes.Add(outbox);
                outbox.Pump(sender.SessionEpoch, true, Send, out string reason);
                if (reason != null) Log("[PlayerDeath] The death receipt waits to be sent: " + reason);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[PlayerDeath] Receipt not submitted: " + ex.Message);
            }
        }

        /// <summary>Called once per frame from the transport tick. Resends what the host has not answered.</summary>
        internal static void Pump()
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            ulong epoch = sender == null ? 0UL : sender.SessionEpoch;
            bool open = sender != null && !sender.IsClosed;
            if (open) RestoreStoredReceipts(epoch);
            if (outboxes.Count == 0) return;
            foreach (PlayerDeathReceiptOutbox outbox in outboxes.ToArray())
            {
                try { outbox.Pump(epoch, open, Send, out string _); }
                catch (Exception ex) { CoopMod.Logger.LogWarning("[PlayerDeath] Receipt pump: " + ex.Message); }
            }

            foreach (PlayerDeathReceiptOutbox outbox in outboxes)
                if (!outbox.IsPending && outbox.Answered) MemberLocalStateGlue.ForgetDeathReceipt(outbox.Receipt);
            outboxes.RemoveAll(outbox => !outbox.IsPending);
        }

        // Sends again the receipts the member store kept for this campaign and player and that no outbox holds. A
        // receipt is restored once per session epoch, and a failed lookup is retried after two seconds.
        private static void RestoreStoredReceipts(ulong epoch)
        {
            if (receiptsRestored && restoredReceiptEpoch == epoch) return;
            int now = Environment.TickCount;
            if (receiptRestoreTick != 0 && unchecked(now - receiptRestoreTick) < 2000) return;
            receiptRestoreTick = now;
            List<MemberDeathReceiptEntry> stored;
            if (!MemberLocalStateGlue.TryCopyStoredReceipts(out stored)) return;
            receiptsRestored = true;
            restoredReceiptEpoch = epoch;
            foreach (MemberDeathReceiptEntry entry in stored)
            {
                bool held = false;
                foreach (PlayerDeathReceiptOutbox outbox in outboxes)
                {
                    PlayerDeathReceipt have = outbox.Receipt;
                    if (have.VictimSteamId == entry.VictimSteamId && have.DeathNumber == entry.DeathNumber &&
                        have.Nonce == entry.Nonce) { held = true; break; }
                }
                if (held) continue;
                var receipt = new PlayerDeathReceipt(entry.VictimSteamId, entry.DeathNumber, entry.Nonce,
                    entry.PenaltyRed, entry.PenaltyGreen, entry.PenaltyBlue, entry.RestoredHp);
                if (PlayerDeathReceiptWire.IsWellFormed(receipt))
                    outboxes.Add(new PlayerDeathReceiptOutbox(receipt, epoch, Log));
            }
        }

        /// <summary>The live notice seam, installed with the other host seams before the composition begins.</summary>
        internal static IPlayerDeathNotice LiveNotice()
        {
            return new PlayerDeathNoticeLane();
        }

        private static bool Send(byte[] payload, Action<HostCommandOutcome> onOutcome, out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!PlayerDeathReceiptWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the death receipt has no trigger identity";
                return false;
            }

            // No intent: the route is Forbidden, and the nonce in the payload is the identity.
            if (!sender.TrySend(trigger, payload, null, SteamP2PManager.HostCommandNowTicks(),
                    new ReceiptAnswer(onOutcome).HandleReceiptAnswer,
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        private static void RecordHostDeath(PlayerDeathReceipt receipt, ulong hostSteamId)
        {
            HostCommandComposition composition = HostCommandComposition.Current;
            if (composition == null)
            {
                Log("[PlayerDeath] The host's death was not recorded: no host composition.");
                return;
            }

            PlayerDeathReceiptVerdict verdict = PlayerDeathReceiptCommandHandler.RecordLocal(
                composition.Heads, composition.Deaths, PlayerDeathNoticeSeams.Current, hostSteamId, receipt);
            Log("[PlayerDeath] The host's death was recorded in process: " + verdict);
        }

        private static void Log(string message)
        {
            CoopMod.Logger.LogInfo(message);
        }

        /// <summary>
        /// One line to the other players: the lobby's system line to each member, and the host's own
        /// chat for a host who is a recipient. The victim is never a recipient.
        /// </summary>
        /// <summary>The member's answer lane for death.penalty-receipt:v1. The sender's outcome goes to the outbox.</summary>
        private sealed class ReceiptAnswer
        {
            private readonly Action<HostCommandOutcome> onOutcome;

            public ReceiptAnswer(Action<HostCommandOutcome> onOutcome)
            {
                this.onOutcome = onOutcome;
            }

            internal void HandleReceiptAnswer(HostCommandOutcome outcome)
            {
                if (onOutcome != null)
                    onOutcome(outcome);
            }
        }

        private sealed class PlayerDeathNoticeLane : IPlayerDeathNotice
        {
            public void Announce(ulong victimSteamId, ulong[] recipients)
            {
                try
                {
                    string name = SteamManager.Initialized
                        ? SteamFriends.GetFriendPersonaName(new CSteamID(victimSteamId))
                        : null;
                    string line = PlayerDeathReceiptWire.DeathNoticeLine(name);
                    ulong local = SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;
                    var others = new List<ulong>();
                    bool hostIsRecipient = false;
                    foreach (ulong recipient in recipients)
                    {
                        if (recipient == local) hostIsRecipient = true;
                        else others.Add(recipient);
                    }

                    if (hostIsRecipient) ChatManager.AddMessage("[System] " + line);
                    if (others.Count > 0) LobbyChatSync.SendSystemLineTo(others, line);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[PlayerDeath] Notice not relayed: " + ex.Message);
                }
            }
        }
    }
}
