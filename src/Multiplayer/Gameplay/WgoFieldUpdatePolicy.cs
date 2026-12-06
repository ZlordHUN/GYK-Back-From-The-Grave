using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared framing and value rules for batched WGO field updates (hp,
    /// durability, work progress) on the combat channel. Senders and receivers
    /// use the same bounds so a batch this build can produce is always a batch
    /// the other side can consume, without trusting the announced count.
    /// </summary>
    internal static class WgoFieldUpdatePolicy
    {
        internal const int MaxUpdatesPerBatch = 32;
        internal const int MaxPendingUpdates = 320;

        // One wire entry: unique id (long) plus the field value (float).
        private const int EntryBytes = sizeof(long) + sizeof(float);

        // Queued values must be finite; NaN or infinity must never reach a
        // partner's WGO state. net46 has no float.IsFinite, so test both.
        internal static bool IsFiniteValue(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsQueueableValue(float value) => IsFiniteValue(value);

        // Reads the entry count that follows the sequence, subtype and
        // version. The count must be in [1, MaxUpdatesPerBatch] and the
        // remaining bytes must cover the full entry block it announces, so a
        // truncated payload is dropped as a whole batch instead of applying a
        // partial set and throwing mid-loop.
        internal static bool TryReadBatchCount(BinaryReader reader, out int count)
        {
            count = 0;
            if (reader == null)
                return false;

            ushort announced;
            try
            {
                announced = reader.ReadUInt16();
            }
            catch (EndOfStreamException)
            {
                return false;
            }

            if (announced < 1 || announced > MaxUpdatesPerBatch)
                return false;

            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (remaining < (long)announced * EntryBytes)
                return false;

            count = announced;
            return true;
        }

        // Field updates may only land on existing, living, non-player WGOs.
        // Player hp belongs to the CharacterBody path, and a late batch must
        // never heal or resurrect a WGO that is already dead.
        internal static bool AllowsFieldApplication(bool found, bool isPlayer, bool isDead) =>
            found && !isPlayer && !isDead;

        // Absolute hp: negative values arrive as 0. There is no upper clamp
        // here: AllowsHpWithinMax refuses a member's value above the target's
        // own maximum, and WorkIndicatorSync applies the shared clamp where
        // that is known.
        internal static bool TryNormalizeHp(float value, out float normalized)
        {
            normalized = 0f;
            if (!IsQueueableValue(value))
                return false;

            normalized = value < 0f ? 0f : value;
            return true;
        }

        // Health a member sends above the target's own maximum is refused
        // (product decision of 2026-10-28). Damage stays at or under the
        // maximum, so it still applies; the tolerance, 0.1% of the maximum and
        // never less than 0.001, absorbs float noise between two machines
        // evaluating the same maximum. An object whose definition gives no
        // health (maximum 0), or whose maximum is negative, not finite or
        // cannot be evaluated, is not capped.
        internal const float MaxHpTolerance = 0.001f;

        internal static bool AllowsHpWithinMax(float hp, float maxHp) =>
            !(maxHp > 0f) || hp <= maxHp + MaxHpTolerance * Math.Max(1f, maxHp);

        // Durability lives in [0, 1]; a malformed payload can neither make an
        // object indestructible nor drive durability below empty.
        internal static bool TryNormalizeDurability(float value, out float normalized)
        {
            return TryNormalizeUnitRange(value, out normalized);
        }

        // Work progress is normalized into [0, 1] before the shared
        // work-indicator clamp, which may return a target-relative value.
        internal static bool TryNormalizeProgress(float value, out float normalized)
        {
            return TryNormalizeUnitRange(value, out normalized);
        }

        private static bool TryNormalizeUnitRange(float value, out float normalized)
        {
            normalized = 0f;
            if (!IsQueueableValue(value))
                return false;

            normalized = value < 0f ? 0f : (value > 1f ? 1f : value);
            return true;
        }
    }
}
