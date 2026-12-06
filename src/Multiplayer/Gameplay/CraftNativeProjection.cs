using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pure expected readback of the existing v4 projection after native craft
    /// deserialization and the adapter's progress, gratitude and pause writes.
    /// This is not consumed-item custody or a complete crafting baseline.
    /// </summary>
    internal static class CraftNativeProjection
    {
        internal static CraftSync.CraftStateEntry Expected(CraftSync.CraftStateEntry before,
            CraftSync.CraftStateEntry incoming, float appliedProgress)
        {
            if (before == null || incoming == null || !Finite(appliedProgress)) return null;
            // Station identity belongs to the resolved native target, which may
            // have been found by tag/position rather than the incoming UID.
            var result = new CraftSync.CraftStateEntry
            {
                UniqueId = before.UniqueId, ObjId = Text(before.ObjId), CustomTag = Text(before.CustomTag),
                PosX = before.PosX, PosY = before.PosY, PosZ = before.PosZ,
                Available = incoming.Available, Progress = Clamp01(appliedProgress),
                LastCraftId = Text(incoming.LastCraftId), LastCraftId2 = Text(incoming.LastCraftId2),
                CurLastCraftSlot = incoming.CurLastCraftSlot,
                IsCurrentCraftGratitude = incoming.IsCurrentCraftGratitude,
                WorkerIsPaused = incoming.WorkerIsPaused,
                CurrentCraftId = "", CurItemId = "", DurItemId = "",
                Queue = new List<CraftSync.CraftQueueEntry>()
            };
            // Deserialize writes enable/history first, then returns when disabled.
            // Native serialization retains quality fields before its own early
            // return, while hiding active state, items, gratitude spent and queue.
            var quality = incoming.Available ? incoming : before;
            result.MultiqualityItemId = Text(quality.MultiqualityItemId);
            result.HasMultiqualityResult = quality.HasMultiqualityResult;
            if (quality.HasMultiqualityResult)
            {
                result.MultiqualityResultValueItems = quality.MultiqualityResultValueItems;
                result.MultiqualityResultValuePerks = quality.MultiqualityResultValuePerks;
                result.MultiqualityResultValueDifficulty = quality.MultiqualityResultValueDifficulty;
                result.MultiqualityResultQp1 = quality.MultiqualityResultQp1;
                result.MultiqualityResultQp2 = quality.MultiqualityResultQp2;
                result.MultiqualityResultQp3 = quality.MultiqualityResultQp3;
            }
            if (!incoming.Available) return result;

            // Native stores a raw current definition even for an idle entry, but
            // its serializer exposes the ID/amount only for an effective craft.
            result.IsCrafting = incoming.IsCrafting && !string.IsNullOrEmpty(incoming.CurrentCraftId);
            if (result.IsCrafting)
            {
                result.CurrentCraftId = incoming.CurrentCraftId;
                result.CraftAmount = incoming.CraftAmount;
            }
            result.CurItemId = Text(incoming.CurItemId);
            result.CurItemDur = result.CurItemId.Length == 0 ? 0f : Clamp01(incoming.CurItemDur);
            result.DurItemId = Text(incoming.DurItemId);
            result.DurItemDur = result.DurItemId.Length == 0 ? 0f : Clamp01(incoming.DurItemDur);
            result.IsGratitudeSpent = incoming.IsGratitudeSpent;
            if (incoming.Queue != null)
            {
                foreach (var item in incoming.Queue)
                {
                    if (item == null) return null;
                    result.Queue.Add(new CraftSync.CraftQueueEntry
                    {
                        Id = Text(item.Id), N = item.N, Infinite = item.Infinite,
                        IsGratitudePointsCraft = item.IsGratitudePointsCraft
                    });
                }
            }
            return result;
        }

        internal static bool Matches(CraftSync.CraftStateEntry expected, CraftSync.CraftStateEntry observed)
        {
            if (expected == null || observed == null ||
                expected.UniqueId != observed.UniqueId || !SameText(expected.ObjId, observed.ObjId) ||
                !SameText(expected.CustomTag, observed.CustomTag) ||
                !SameFloat(expected.PosX, observed.PosX) || !SameFloat(expected.PosY, observed.PosY) ||
                !SameFloat(expected.PosZ, observed.PosZ) || !SameFloat(expected.Progress, observed.Progress) ||
                expected.IsCurrentCraftGratitude != observed.IsCurrentCraftGratitude ||
                expected.WorkerIsPaused != observed.WorkerIsPaused) return false;
            return MatchesSerializedState(expected, observed);
        }

        /// <summary>
        /// The raw serialized v4 request must already match, independently of the
        /// adapter-owned progress, current-gratitude, pause and visible-item
        /// durability fields, plus the pending queue of an effective active
        /// craft. Other raw and normalized serialized fields must still match;
        /// hidden durability/queue requests are not silently discarded.
        /// This is not a same-operation or complete item-custody proof.
        /// </summary>
        internal static bool CanPreserveSerializedState(CraftSync.CraftStateEntry before,
            CraftSync.CraftStateEntry incoming)
        {
            bool activeQueue = before != null && incoming != null &&
                before.Available && incoming.Available && before.IsCrafting && incoming.IsCrafting &&
                !string.IsNullOrEmpty(before.CurrentCraftId) && !string.IsNullOrEmpty(incoming.CurrentCraftId);
            if (!MatchesSerializedState(before, incoming, allowVisibleDurabilityChanges: true,
                allowActiveQueueChanges: activeQueue)) return false;
            // Phase D d-craft4r: a part whose parameters change is not the same native item, so it is never preserved.
            if (before == null || incoming == null || !SameBodyPartParameters(before, incoming)) return false;
            // Comparing Expected alone could erase requested hidden fields when
            // disabled/idle. The raw comparison above must succeed first.
            var expected = Expected(before, incoming, before.Progress);
            return MatchesSerializedState(before, expected, allowVisibleDurabilityChanges: true,
                allowActiveQueueChanges: activeQueue);
        }

        private static bool SameBodyPartParameters(CraftSync.CraftStateEntry left, CraftSync.CraftStateEntry right)
        {
            var leftKeys = left.CurItemParamKeys ?? new List<string>(0);
            var leftValues = left.CurItemParamValues ?? new List<float>(0);
            var rightKeys = right.CurItemParamKeys ?? new List<string>(0);
            var rightValues = right.CurItemParamValues ?? new List<float>(0);
            if (leftKeys.Count != rightKeys.Count || leftValues.Count != leftKeys.Count || rightValues.Count != rightKeys.Count) return false;
            for (int i = 0; i < leftKeys.Count; i++)
                if (!string.Equals(leftKeys[i], rightKeys[i], StringComparison.Ordinal) || leftValues[i] != rightValues[i]) return false;
            return true;
        }

        private static bool MatchesSerializedState(CraftSync.CraftStateEntry expected,
            CraftSync.CraftStateEntry observed, bool allowVisibleDurabilityChanges = false,
            bool allowActiveQueueChanges = false)
        {
            if (expected == null || observed == null || expected.Available != observed.Available ||
                expected.IsCrafting != observed.IsCrafting || !SameText(expected.CurrentCraftId, observed.CurrentCraftId) ||
                expected.CraftAmount != observed.CraftAmount ||
                !SameText(expected.CurItemId, observed.CurItemId) ||
                !SameDurability(expected.CurItemDur, observed.CurItemDur,
                    allowVisibleDurabilityChanges && expected.Available && !string.IsNullOrEmpty(expected.CurItemId)) ||
                !SameText(expected.DurItemId, observed.DurItemId) ||
                !SameDurability(expected.DurItemDur, observed.DurItemDur,
                    allowVisibleDurabilityChanges && expected.Available && !string.IsNullOrEmpty(expected.DurItemId)) ||
                !SameText(expected.MultiqualityItemId, observed.MultiqualityItemId) ||
                expected.HasMultiqualityResult != observed.HasMultiqualityResult ||
                !SameText(expected.LastCraftId, observed.LastCraftId) || !SameText(expected.LastCraftId2, observed.LastCraftId2) ||
                expected.CurLastCraftSlot != observed.CurLastCraftSlot ||
                expected.IsGratitudeSpent != observed.IsGratitudeSpent) return false;
            // Absent optional quality floats are not represented by the v4 wire
            // or detached native capture. Null strings/queues likewise normalize
            // to empty, but queue order and every represented value are exact.
            if (expected.HasMultiqualityResult &&
                (!SameFloat(expected.MultiqualityResultValueItems, observed.MultiqualityResultValueItems) ||
                 !SameFloat(expected.MultiqualityResultValuePerks, observed.MultiqualityResultValuePerks) ||
                 !SameFloat(expected.MultiqualityResultValueDifficulty, observed.MultiqualityResultValueDifficulty) ||
                 !SameFloat(expected.MultiqualityResultQp1, observed.MultiqualityResultQp1) ||
                 !SameFloat(expected.MultiqualityResultQp2, observed.MultiqualityResultQp2) ||
                 !SameFloat(expected.MultiqualityResultQp3, observed.MultiqualityResultQp3))) return false;
            // Definition preflight separately proves every incoming queued ID.
            // Only the preservation predicate can permit a changed pending
            // queue; applied readback always compares its exact ordered values.
            if (allowActiveQueueChanges)
                return IsBoundedQueue(expected.Queue) && IsBoundedQueue(observed.Queue);
            int count = expected.Queue == null ? 0 : expected.Queue.Count;
            if (count != (observed.Queue == null ? 0 : observed.Queue.Count)) return false;
            for (int i = 0; i < count; i++)
            {
                var left = expected.Queue[i]; var right = observed.Queue[i];
                if (left == null || right == null || !SameText(left.Id, right.Id) || left.N != right.N ||
                    left.Infinite != right.Infinite || left.IsGratitudePointsCraft != right.IsGratitudePointsCraft) return false;
            }
            return true;
        }

        private static bool IsBoundedQueue(List<CraftSync.CraftQueueEntry> queue)
        {
            if (queue == null) return true;
            if (queue.Count > CraftSnapshotCodec.MaxQueueItems) return false;
            for (int i = 0; i < queue.Count; i++)
                if (queue[i] == null || string.IsNullOrEmpty(queue[i].Id)) return false;
            return true;
        }

        private static string Text(string value) => value ?? "";
        private static bool SameText(string left, string right) => string.Equals(Text(left), Text(right), StringComparison.Ordinal);
        private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool SameDurability(float left, float right, bool allowChange) =>
            Finite(left) && Finite(right) && (allowChange || SameFloat(left, right));
        private static bool SameFloat(float left, float right) => Finite(left) && Finite(right) &&
            new FloatBits { Value = left }.Bits == new FloatBits { Value = right }.Bits;

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }
    }
}
