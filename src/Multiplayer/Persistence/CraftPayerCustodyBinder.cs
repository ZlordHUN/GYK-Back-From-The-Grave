using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>The host's binding as the running game reports it: the identity of its game and of its campaign.</summary>
    public sealed class CraftPayerCustodyBinding
    {
        public CraftPayerCustodyBinding(object gameKey, Guid campaignId)
        {
            GameKey = gameKey;
            CampaignId = campaignId;
        }

        /// <summary>Compared with Equals: the product's key names one game object identity.</summary>
        public object GameKey { get; }

        public Guid CampaignId { get; }
    }

    /// <summary>
    /// What the binder needs from the running game. The product implements it in a few lines (CraftPayerCustodyRuntime);
    /// everything else about the binding is compiled and tested in the portable suites.
    /// </summary>
    public interface ICraftPayerCustodyHostSource
    {
        /// <summary>True only in the host's game of a campaign; false keeps the current binding.</summary>
        bool TryReadBinding(out CraftPayerCustodyBinding binding);

        /// <summary>Reads the custody section of the campaign's admitted head. False means nothing may be registered.</summary>
        bool TryReadHead(Guid campaignId, out CraftPayerCustodyLedger ledger, out string failure);
    }

    /// <summary>
    /// Optional, callback-free proof that the exact binding already held by the binder is still the current host
    /// world. Implementations may use lifecycle references and the currently discovered receipt identity, but must
    /// leave durable receipt verification to the boundaries that read or mutate campaign state.
    /// </summary>
    internal interface ICraftPayerCustodyIdleHostSource : ICraftPayerCustodyHostSource
    {
        bool IsCurrentBindingWithoutStorageRead(CraftPayerCustodyBinding binding);
    }

    /// <summary>
    /// The host's binding of the live custody set (Phase A WP-6 stage 1). <see cref="Tick"/> runs on the craft
    /// system's own update: it seeds the set from the admitted head and registers it only after the seed succeeded.
    /// A change of game or campaign unbinds first. A seed that cannot be read keeps the old binding and registers
    /// nothing, so stored custody is never replaced with an empty set.
    /// </summary>
    public static class CraftPayerCustodyBinder
    {
        private static readonly object gate = new object();
        private static readonly HashSet<string> noted = new HashSet<string>(StringComparer.Ordinal);
        private static ICraftPayerCustodyHostSource source;
        private static CraftPayerCustodyBinding bound;

        /// <summary>Diagnostic sink of the product; null keeps the binder silent.</summary>
        public static Action<string> Log;

        public static void SetSource(ICraftPayerCustodyHostSource value)
        {
            lock (gate) source = value;
        }

        public static bool IsBound
        {
            get { lock (gate) return bound != null; }
        }

        public static void Tick()
        {
            ICraftPayerCustodyHostSource read;
            lock (gate) read = source;
            if (read == null) return;

            if (TrySkipIdleTick(read)) return;

            CraftPayerCustodyBinding now;
            try
            {
                if (!read.TryReadBinding(out now) || now == null) return;
            }
            catch (Exception)
            {
                NoteOnce("binding", "the host binding could not be read; the custody binding is kept as it was");
                return;
            }
            lock (gate)
            {
                if (bound != null && Equals(bound.GameKey, now.GameKey) && bound.CampaignId == now.CampaignId &&
                    CraftPayerCustodyLiveRegistry.Current != null)
                    return;
                if (bound != null)
                {
                    CraftPayerCustodyLiveRegistry.Unbind();
                    bound = null;
                }
                CraftPayerCustodyLedger seed;
                string failure;
                try
                {
                    if (!read.TryReadHead(now.CampaignId, out seed, out failure) || seed == null)
                    {
                        NoteOnce("seed:" + failure, "the campaign head's craft custody could not be read (" + failure +
                            "); it is tried again, and nothing is recorded meanwhile");
                        return;
                    }
                }
                catch (Exception)
                {
                    NoteOnce("seed:throw", "the campaign head's craft custody could not be read; it is tried again");
                    return;
                }
                if (!CraftPayerCustodyLiveRegistry.Bind(now.CampaignId, seed))
                {
                    NoteOnce("bind", "the craft custody seed of the campaign could not be registered; host-paid crafts run as before");
                    return;
                }
                bound = now;
                Emit("host custody bound (campaign " + now.CampaignId + ", " + seed.Count + " record(s) from the head)");
            }
        }

        private static bool TrySkipIdleTick(ICraftPayerCustodyHostSource read)
        {
            if (!(read is ICraftPayerCustodyIdleHostSource idleSource)) return false;
            CraftPayerCustodyBinding current;
            CraftPayerCustodyLiveSet live;
            lock (gate)
            {
                if (!ReferenceEquals(source, read) || bound == null) return false;
                current = bound;
                live = CraftPayerCustodyLiveRegistry.Current;
                if (live == null || live.CampaignId != current.CampaignId) return false;
            }

            bool isCurrent;
            try { isCurrent = idleSource.IsCurrentBindingWithoutStorageRead(current); }
            catch (Exception) { return false; }
            if (!isCurrent) return false;

            lock (gate)
                return ReferenceEquals(source, read) && ReferenceEquals(bound, current) &&
                    ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, live);
        }

        private static void NoteOnce(string key, string message)
        {
            bool first;
            lock (gate) first = noted.Add(key);
            if (first) Emit(message);
        }

        private static void Emit(string message)
        {
            Action<string> sink = Log;
            if (sink != null) sink(message);
        }
    }
}
