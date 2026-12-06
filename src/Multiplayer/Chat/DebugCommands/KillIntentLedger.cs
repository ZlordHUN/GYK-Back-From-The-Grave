using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Where one <c>/kill</c> intent stands, as far as one party knows it. The
    /// issuer sees Queued, then the host's answer, then the target's outcome. The
    /// host sees HostRefused or HostApproved, then the target's outcome. The
    /// target sees only its own terminal outcome for a grant it received.
    /// </summary>
    public enum KillIntentStage : byte
    {
        None = 0,

        /// <summary>The issuer sent the request and waits for the host.</summary>
        Queued = 1,

        /// <summary>The host refused the request. Terminal.</summary>
        HostRefused = 2,

        /// <summary>The host forwarded the grant to the target and waits for its outcome.</summary>
        HostApproved = 3,

        /// <summary>The target's native death started. Terminal.</summary>
        Executed = 4,

        /// <summary>The target refused the grant, or its death did not start. Terminal.</summary>
        TargetRefused = 5
    }

    /// <summary>What a ledger did with one recorded transition.</summary>
    public enum KillIntentVerdict : byte
    {
        /// <summary>The transition was legal and is now stored.</summary>
        Recorded = 0,

        /// <summary>The same stage is already stored. Nothing changed.</summary>
        Duplicate = 1,

        /// <summary>The intent is not stored and the transition may not start it.</summary>
        Unknown = 2,

        /// <summary>The target differs, or the stage does not follow the stored one.</summary>
        Conflict = 3,

        /// <summary>The ledger has no room for a new intent. Nothing is evicted.</summary>
        Full = 4
    }

    /// <summary>
    /// One intent's identity: the session epoch it was issued in, the Steam ID of
    /// the actor that issued it, and the intent ID that actor chose.
    /// </summary>
    public readonly struct KillIntentKey : IEquatable<KillIntentKey>
    {
        public KillIntentKey(ulong epoch, ulong issuer, ulong intent)
        {
            Epoch = epoch;
            Issuer = issuer;
            Intent = intent;
        }

        public ulong Epoch { get; }
        public ulong Issuer { get; }
        public ulong Intent { get; }

        public bool Equals(KillIntentKey other) =>
            Epoch == other.Epoch && Issuer == other.Issuer && Intent == other.Intent;

        public override bool Equals(object obj) => obj is KillIntentKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)2166136261;
                hash = (hash ^ Epoch.GetHashCode()) * 16777619;
                hash = (hash ^ Issuer.GetHashCode()) * 16777619;
                hash = (hash ^ Intent.GetHashCode()) * 16777619;
                return hash;
            }
        }
    }

    /// <summary>The stored state of one intent: its target, stage and last notice.</summary>
    public sealed class KillIntentEntry
    {
        internal KillIntentEntry(ulong target, KillIntentStage stage, string message)
        {
            Target = target;
            Stage = stage;
            Message = message;
        }

        public ulong Target { get; }
        public KillIntentStage Stage { get; internal set; }
        public string Message { get; internal set; }
    }

    /// <summary>
    /// A bounded, session-memory table of <c>/kill</c> intents and their stages.
    /// It holds no save state and is cleared with the session. A transition is
    /// accepted only in the order the lane allows, and only for the stored target,
    /// so a repeated or out-of-order frame changes nothing. The caller checks the
    /// sender and the session before it calls.
    /// </summary>
    public sealed class KillIntentLedger
    {
        /// <summary>Bound on remembered intents per ledger. Full refuses; nothing is evicted.</summary>
        public const int Capacity = 64;

        private readonly Dictionary<KillIntentKey, KillIntentEntry> entries =
            new Dictionary<KillIntentKey, KillIntentEntry>();

        public int Count => entries.Count;

        public bool TryGet(KillIntentKey key, out KillIntentEntry entry) =>
            entries.TryGetValue(key, out entry);

        /// <summary>True when <see cref="Record"/> could store this key without refusing for room.</summary>
        public bool HasRoomFor(KillIntentKey key) =>
            entries.ContainsKey(key) || entries.Count < Capacity;

        /// <summary>
        /// Record a transition to <paramref name="to"/>. When the key is new,
        /// <paramref name="mayStart"/> says whether this party may start it.
        /// </summary>
        public KillIntentVerdict Record(
            KillIntentKey key,
            ulong target,
            KillIntentStage to,
            string message,
            bool mayStart,
            out KillIntentEntry entry)
        {
            entry = null;
            if (to == KillIntentStage.None || target == 0UL)
                return KillIntentVerdict.Conflict;

            message = message ?? string.Empty;
            if (!entries.TryGetValue(key, out entry))
            {
                if (!mayStart)
                    return KillIntentVerdict.Unknown;
                if (entries.Count >= Capacity)
                    return KillIntentVerdict.Full;

                entry = new KillIntentEntry(target, to, message);
                entries[key] = entry;
                return KillIntentVerdict.Recorded;
            }

            if (entry.Target != target)
                return KillIntentVerdict.Conflict;
            if (entry.Stage == to)
                return KillIntentVerdict.Duplicate;
            if (!IsLegalNext(entry.Stage, to))
                return KillIntentVerdict.Conflict;

            entry.Stage = to;
            entry.Message = message;
            return KillIntentVerdict.Recorded;
        }

        /// <summary>Forget every intent. Called when the session ends.</summary>
        public void Clear() => entries.Clear();

        /// <summary>
        /// The lane's order: Queued, then HostApproved or HostRefused; then, after
        /// HostApproved, Executed or TargetRefused. A first record may be any stage.
        /// Terminal stages have no successor.
        /// </summary>
        public static bool IsLegalNext(KillIntentStage from, KillIntentStage to)
        {
            switch (from)
            {
                case KillIntentStage.None:
                    return to != KillIntentStage.None;
                case KillIntentStage.Queued:
                    return to == KillIntentStage.HostApproved || to == KillIntentStage.HostRefused;
                case KillIntentStage.HostApproved:
                    return to == KillIntentStage.Executed || to == KillIntentStage.TargetRefused;
                default:
                    return false;
            }
        }
    }
}
