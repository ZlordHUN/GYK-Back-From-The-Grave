using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Installs one verified native-callback scope before validating it, then restores the prior scope
    /// after the callback. The thread-local stack prevents a nested callback from borrowing another event's proof.
    /// </summary>
    internal sealed class AchievementNativeCallbackScopeAuthority<T> where T : class
    {
        private readonly ThreadLocal<T> current = new ThreadLocal<T>();

        internal T Current => current.Value;

        internal bool IsCurrent(T receipt) => receipt != null && ReferenceEquals(current.Value, receipt);

        internal void ClearCurrent() => current.Value = null;

        internal IDisposable Enter(T scope, Func<T, bool> validate)
        {
            T previous = current.Value;
            current.Value = scope;
            bool valid;
            try
            {
                valid = scope != null && validate != null && validate(scope);
            }
            catch
            {
                current.Value = previous;
                throw;
            }

            if (!valid)
            {
                current.Value = previous;
                return null;
            }

            return new CallbackScope(this, scope, previous);
        }

        private sealed class CallbackScope : IDisposable
        {
            private readonly AchievementNativeCallbackScopeAuthority<T> owner;
            private readonly T scope;
            private readonly T previous;
            private bool disposed;

            internal CallbackScope(AchievementNativeCallbackScopeAuthority<T> owner, T scope, T previous)
            {
                this.owner = owner;
                this.scope = scope;
                this.previous = previous;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                if (ReferenceEquals(owner.current.Value, scope))
                    owner.current.Value = previous;
            }
        }
    }

    // Decision 114 decisions, portable. The native glue (PlatformSpecific.OnAchievementComplete, the Steam calls, the
    // lobby and the game's balance data) reads the facts below and acts only on the verdicts. Nothing here touches a
    // save: the platform unlock is the only state a relayed id changes.

    /// <summary>What a member does with one relayed id. Values are pinned: appended, never renumbered.</summary>
    internal enum AchievementRelayVerdict : byte
    {
        Apply = 0,
        RefusedHostSelf = 1,
        RefusedSender = 2,
        RefusedEpoch = 3,
        RefusedPlatform = 4,
        RefusedUnknownId = 5,
        AlreadyUnlocked = 6
    }

    /// <summary>
    /// Remembers which ids the host has relayed in one session epoch, so a replayed or back-filled native call
    /// sends an id once. A new epoch starts an empty record. Host-only state; it is never written to a save.
    /// </summary>
    internal sealed class AchievementRelayLedger
    {
        private readonly HashSet<string> relayed = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<ulong, float>> pending =
            new Dictionary<string, Dictionary<ulong, float>>(StringComparer.Ordinal);
        private ulong epoch;

        internal const float RetrySeconds = 1f;

        internal struct Delivery
        {
            internal readonly ulong Epoch;
            internal readonly string Id;
            internal readonly ulong Recipient;

            internal Delivery(ulong epoch, string id, ulong recipient)
            {
                Epoch = epoch;
                Id = id;
                Recipient = recipient;
            }
        }

        /// <summary>Claims the id for this epoch. False when it was already relayed in this epoch, or the epoch is zero.</summary>
        internal bool TryClaim(ulong sessionEpoch, string id)
        {
            if (sessionEpoch == 0UL || !AchievementRelayFrame.IsValidId(id))
                return false;
            EnsureEpoch(sessionEpoch);

            return relayed.Add(id);
        }

        /// <summary>Claims one new completion and freezes exactly its eligible peers for retry.</summary>
        internal bool TryQueue(ulong sessionEpoch, string id, IList<ulong> eligiblePeers, float now)
        {
            if (eligiblePeers == null || eligiblePeers.Count == 0 || !IsFinite(now) ||
                sessionEpoch == 0UL || !AchievementRelayFrame.IsValidId(id))
                return false;

            var recipients = new Dictionary<ulong, float>();
            for (int i = 0; i < eligiblePeers.Count; i++)
            {
                ulong peer = eligiblePeers[i];
                if (peer != 0UL)
                    recipients[peer] = now;
            }
            if (recipients.Count == 0 || !TryClaim(sessionEpoch, id))
                return false;

            pending[id] = recipients;
            return true;
        }

        /// <summary>Copies due deliveries in a stable order without expanding the frozen roster.</summary>
        internal List<Delivery> GetDue(ulong sessionEpoch, float now)
        {
            var due = new List<Delivery>();
            if (sessionEpoch == 0UL || !IsFinite(now))
                return due;
            EnsureEpoch(sessionEpoch);

            var ids = new List<string>(pending.Keys);
            ids.Sort(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                Dictionary<ulong, float> recipients = pending[id];
                var peers = new List<ulong>(recipients.Keys);
                peers.Sort();
                foreach (ulong peer in peers)
                    if (now >= recipients[peer])
                        due.Add(new Delivery(sessionEpoch, id, peer));
            }

            return due;
        }

        /// <summary>Removes an accepted transport send or delays a refused one for retry.</summary>
        internal bool RecordAttempt(ulong sessionEpoch, string id, ulong recipient, float now, bool accepted)
        {
            if (sessionEpoch == 0UL || sessionEpoch != epoch || !IsFinite(now) || recipient == 0UL ||
                !pending.TryGetValue(id ?? string.Empty, out Dictionary<ulong, float> recipients) ||
                !recipients.ContainsKey(recipient))
                return false;

            if (accepted)
                recipients.Remove(recipient);
            else
                recipients[recipient] = now + RetrySeconds;
            if (recipients.Count == 0)
                pending.Remove(id);
            return true;
        }

        internal int PendingRecipientCount(ulong sessionEpoch, string id) =>
            sessionEpoch == epoch && id != null && pending.TryGetValue(id, out Dictionary<ulong, float> recipients)
                ? recipients.Count
                : 0;

        /// <summary>True when the id is already claimed in this epoch.</summary>
        internal bool IsClaimed(ulong sessionEpoch, string id)
        {
            if (sessionEpoch == 0UL || !AchievementRelayFrame.IsValidId(id))
                return false;
            EnsureEpoch(sessionEpoch);
            return relayed.Contains(id);
        }

        /// <summary>Forgets every claim, for the end of a session.</summary>
        internal void Reset()
        {
            relayed.Clear();
            pending.Clear();
            epoch = 0UL;
        }

        private void EnsureEpoch(ulong sessionEpoch)
        {
            if (sessionEpoch == epoch)
                return;
            relayed.Clear();
            pending.Clear();
            epoch = sessionEpoch;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    internal static class AchievementRelayPolicy
    {
        /// <summary>
        /// Historical achievement repair from a received host campaign must not write to a member's
        /// platform account. An exact, authenticated host award receipt is the only online override.
        /// Ordinary local save repair remains native.
        /// </summary>
        internal static bool ShouldRunPlatformAward(bool historicalRemoteRepair, bool verifiedHostAwardReceipt)
        {
            return !historicalRemoteRepair || verifiedHostAwardReceipt;
        }

        /// <summary>
        /// The host relays a native unlock of its own game, once, when the platform accepted it. A member never relays:
        /// its own unlock is native and sends nothing, and an id it plays from a relay is not sent back.
        /// </summary>
        internal static bool ShouldRelayUnlock(bool isHost, bool newCampaignCompletion, bool platformAvailable,
            bool unlockVerified, bool alreadyRelayed)
        {
            return isHost && newCampaignCompletion && platformAvailable && unlockVerified && !alreadyRelayed;
        }

        /// <summary>
        /// A member's decision for one id of a relay frame. The host never applies a relay. The sender must be the
        /// session's current lobby owner, the frame must carry the member's own session epoch, the platform must be
        /// available, the id must be a known achievement, and an id the platform already holds is left alone.
        /// </summary>
        internal static AchievementRelayVerdict JudgeMember(bool localIsHost, bool senderIsLobbyOwner,
            ulong frameEpoch, ulong localEpoch, bool platformAvailable, bool knownId, bool alreadyUnlocked)
        {
            if (localIsHost)
                return AchievementRelayVerdict.RefusedHostSelf;
            if (!senderIsLobbyOwner)
                return AchievementRelayVerdict.RefusedSender;
            if (localEpoch == 0UL || frameEpoch != localEpoch)
                return AchievementRelayVerdict.RefusedEpoch;
            if (!platformAvailable)
                return AchievementRelayVerdict.RefusedPlatform;
            if (!knownId)
                return AchievementRelayVerdict.RefusedUnknownId;
            if (alreadyUnlocked)
                return AchievementRelayVerdict.AlreadyUnlocked;
            return AchievementRelayVerdict.Apply;
        }
    }
}
