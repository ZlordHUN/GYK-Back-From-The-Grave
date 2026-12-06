using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What the host decided for one hit operation.</summary>
    internal enum HitVerdict : byte
    {
        /// <summary>Refused for the reason in <see cref="HitResult.Refusal"/>. Nothing changed.</summary>
        Refused = 0,

        /// <summary>Applied once. The target's HP and revision moved.</summary>
        Applied = 1,

        /// <summary>The same attacker, target and operation were already applied in this incarnation. Nothing changed.</summary>
        Duplicate = 2
    }

    /// <summary>Why a hit was refused. <see cref="None"/> for every other verdict.</summary>
    internal enum HitRefusal : byte
    {
        None = 0,
        InvalidAttacker = 1,
        UnknownTarget = 2,
        InvalidTime = 3,
        NonFiniteDamage = 6,
        DamageOutOfBound = 7,
        CadenceExceeded = 8,
        DeadTarget = 10,
        InvalidIncarnation = 11,
        TargetLimit = 12
    }

    /// <summary>
    /// One hit as the host reads it. The attacker and operation ID come from
    /// the authenticated sender, and the incarnation from the session the host
    /// is running. The positions are the host's own measurements, and
    /// <see cref="PositionsMeasured"/> says whether it had them. The damage is
    /// the sender's claim.
    /// </summary>
    internal struct HitIntent
    {
        public ulong Attacker;
        public ulong OperationId;

        /// <summary>The host session incarnation the sender bound to.</summary>
        public ulong Incarnation;

        /// <summary>False when the sender is not in the lobby now.</summary>
        public bool AttackerPresent;

        public long TargetUniqueId;

        /// <summary>The damage the attacker claims. Bounded by the target's maximum HP.</summary>
        public float DamageClaim;

        public bool PositionsMeasured;
        public float AttackerX;
        public float AttackerY;
        public float TargetX;
        public float TargetY;
    }

    /// <summary>The host's answer to one hit, with the target's state after it.</summary>
    internal struct HitResult
    {
        public HitVerdict Verdict;
        public HitRefusal Refusal;
        public ulong Revision;
        public float Hp;
        public bool HasTargetState;
        public bool Died;

        /// <summary>True only for the one applied hit that killed the target. That hit issues the one drop set.</summary>
        public bool DropSetIssued;

        /// <summary>The attacker of the lethal hit, or 0 when nothing died.</summary>
        public ulong Killer;

        /// <summary>Observed, not refused: the measured distance is past <see cref="HitArbitrationModel.MaximumRange"/>.</summary>
        public bool RangeObserved;

        /// <summary>Observed, not refused: the host had no measurement of the positions.</summary>
        public bool Unplaced;
    }

    /// <summary>Normalizes a completed native hit before it becomes a host claim.</summary>
    internal static class HitArbitrationPolicy
    {
        /// <summary>
        /// Bounds a finite positive native damage delta to one target's maximum HP. Native hits may
        /// exceed that maximum, but the host's wire/model bound stays strict and the lethal result is
        /// unchanged. This helper is for locally observed native hits only; remote claims are never
        /// normalized on receipt.
        /// </summary>
        internal static float CanonicalizeNativeDamage(float damage, float maximumHp)
        {
            if (!IsPositiveFinite(damage) || !IsPositiveFinite(maximumHp))
                return 0f;
            return Math.Min(damage, maximumHp);
        }

        private static bool IsPositiveFinite(float value) =>
            value > 0f && !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// The host's arbitration of melee hits on shared enemies. It is a pure
    /// model: it holds one canonical HP, maximum, revision and death state per
    /// tracked target, for one session incarnation. Nothing here reads or sends
    /// a frame.
    ///
    /// Rules, in the order they are checked:
    /// 1. A hit with a zero attacker or operation ID, or from an attacker that
    ///    is not present, is refused.
    /// 2. A hit from another incarnation is refused.
    /// 3. A hit on an untracked target is refused.
    /// 4. A hit whose attacker, target and operation were already applied is a
    ///    duplicate. Nothing changes.
    /// 5. A hit on a dead target is refused.
    /// 6. A non-finite time is refused.
    /// 7. A damage claim that is not finite, is not above zero, or is above the
    ///    target's maximum HP is refused. A claim is never clamped.
    /// 8. An attacker that already made <see cref="MaximumHitsPerWindow"/>
    ///    accepted hits on one target within <see cref="CadenceWindowSeconds"/>
    ///    is refused. The count is per attacker and target.
    /// 9. Range is observed, not refused: the answer says so. So is a missing
    ///    measurement (Unplaced).
    ///
    /// Every applied hit moves the revision up by one, and so does every
    /// canonical write from <see cref="SetCanonicalHp"/>. A refused hit moves
    /// nothing. Duplicate memory is bounded: the oldest remembered operation is
    /// forgotten first.
    ///
    /// The cadence and remembered-operation values are placeholders until live
    /// measurement sets them. The range bound is the combat reach bound, which is
    /// also uncalibrated.
    /// </summary>
    internal sealed class HitArbitrationModel
    {
        /// <summary>The combat reach bound. Uncalibrated, as in <see cref="CombatReachObservation"/>. Observed only.</summary>
        public const float MaximumRange = CombatReachObservation.MaximumRange;

        /// <summary>PLACEHOLDER. Accepted hits one attacker may land on one target in one window.</summary>
        public const int MaximumHitsPerWindow = 8;

        /// <summary>PLACEHOLDER. Length of the cadence window, in seconds.</summary>
        public const float CadenceWindowSeconds = 1f;

        /// <summary>
        /// Targets one model tracks at once. A full floor fits with margin; a mob
        /// past this bound is refused with <see cref="HitRefusal.TargetLimit"/> and
        /// keeps the legacy path on every machine.
        /// </summary>
        public const int MaximumTargets = 256;

        /// <summary>Applied operations kept for duplicate detection, oldest forgotten first.</summary>
        public const int MaximumRememberedOperations = 4096;

        private sealed class Target
        {
            internal float Hp;
            internal float MaxHp;
            internal ulong Revision;
            internal bool Dead;
        }

        private struct OperationSlot : IEquatable<OperationSlot>
        {
            public readonly long Target;
            public readonly ulong Operation;

            public OperationSlot(long target, ulong operation)
            {
                Target = target;
                Operation = operation;
            }

            public bool Equals(OperationSlot other) => Target == other.Target && Operation == other.Operation;

            public override bool Equals(object obj) => obj is OperationSlot other && Equals(other);

            public override int GetHashCode() => unchecked((int)(Target * 17L) ^ (int)Operation);
        }

        private struct OperationRecord
        {
            public ulong Attacker;
            public long Target;
            public ulong Operation;
        }

        private readonly ulong incarnation;
        private readonly Dictionary<long, Target> targets = new Dictionary<long, Target>();

        // Per attacker: the operations it applied, each with its place in the
        // oldest-first order.
        private readonly Dictionary<ulong, Dictionary<OperationSlot, LinkedListNode<OperationRecord>>> operations =
            new Dictionary<ulong, Dictionary<OperationSlot, LinkedListNode<OperationRecord>>>();
        private readonly LinkedList<OperationRecord> operationOrder = new LinkedList<OperationRecord>();
        private int rememberedOperations;

        // Per attacker and target: the accepted hit times inside the window.
        private readonly Dictionary<ulong, Dictionary<long, List<float>>> cadence =
            new Dictionary<ulong, Dictionary<long, List<float>>>();

        /// <summary>A model for one session incarnation. The incarnation must be non-zero.</summary>
        public HitArbitrationModel(ulong incarnation)
        {
            this.incarnation = incarnation;
        }

        /// <summary>The incarnation this model answers for.</summary>
        public ulong Incarnation => incarnation;

        /// <summary>Operations remembered for duplicate detection.</summary>
        public int RememberedOperationCount => rememberedOperations;

        /// <summary>Targets tracked now.</summary>
        public int TargetCount => targets.Count;

        /// <summary>
        /// Starts tracking a live target. False when the unique ID is not
        /// positive, the HP or maximum is not finite and positive, the HP is
        /// above the maximum, the ID is already tracked, or the model is full.
        /// </summary>
        public bool AddTarget(long uniqueId, float hp, float maxHp)
        {
            if (uniqueId <= 0L || !IsPositiveFinite(hp) || !IsPositiveFinite(maxHp) || hp > maxHp ||
                targets.ContainsKey(uniqueId) || targets.Count >= MaximumTargets)
            {
                return false;
            }

            targets[uniqueId] = new Target { Hp = hp, MaxHp = maxHp };
            return true;
        }

        /// <summary>
        /// Stops tracking a target and frees its duplicate and cadence entries.
        /// False when the target was not tracked.
        /// </summary>
        public bool RemoveTarget(long uniqueId)
        {
            if (!targets.Remove(uniqueId))
                return false;

            var stale = new List<OperationRecord>();
            foreach (OperationRecord record in operationOrder)
            {
                if (record.Target == uniqueId)
                    stale.Add(record);
            }

            foreach (OperationRecord record in stale)
                ForgetOperation(record.Attacker, record.Target, record.Operation);

            foreach (Dictionary<long, List<float>> perTarget in cadence.Values)
                perTarget.Remove(uniqueId);
            return true;
        }

        /// <summary>
        /// Drops a departed attacker's duplicate and cadence entries. Its later
        /// hits are refused by the caller as an absent attacker.
        /// </summary>
        public void ReleaseActor(ulong attacker)
        {
            if (operations.TryGetValue(attacker, out Dictionary<OperationSlot, LinkedListNode<OperationRecord>> slots))
            {
                foreach (LinkedListNode<OperationRecord> node in slots.Values)
                    operationOrder.Remove(node);
                rememberedOperations -= slots.Count;
                operations.Remove(attacker);
            }

            cadence.Remove(attacker);
        }

        /// <summary>
        /// Sets a tracked target's canonical HP from a write that is not a hit
        /// (a script, a heal, a respawn). The value is held at zero or above and
        /// at most the maximum, and the revision moves by one. False when the
        /// target is not tracked or the value is not finite.
        /// </summary>
        public bool SetCanonicalHp(long uniqueId, float hp)
        {
            if (!targets.TryGetValue(uniqueId, out Target target) || !IsFinite(hp))
                return false;

            target.Hp = Math.Max(0f, Math.Min(target.MaxHp, hp));
            target.Revision++;
            if (target.Hp <= 0f)
                target.Dead = true;
            return true;
        }

        /// <summary>Reads a tracked target's state. False when the target is not tracked.</summary>
        public bool TryRead(long uniqueId, out float hp, out float maxHp, out ulong revision, out bool dead)
        {
            hp = 0f;
            maxHp = 0f;
            revision = 0UL;
            dead = false;
            if (!targets.TryGetValue(uniqueId, out Target target))
                return false;

            hp = target.Hp;
            maxHp = target.MaxHp;
            revision = target.Revision;
            dead = target.Dead;
            return true;
        }

        /// <summary>Decides one hit. See the class summary for the order of the checks.</summary>
        public HitResult Apply(HitIntent hit, float now)
        {
            if (hit.Attacker == 0UL || hit.OperationId == 0UL || !hit.AttackerPresent)
                return Refuse(HitRefusal.InvalidAttacker, null);

            if (hit.Incarnation != incarnation)
                return Refuse(HitRefusal.InvalidIncarnation, null);

            if (!targets.TryGetValue(hit.TargetUniqueId, out Target target))
                return Refuse(HitRefusal.UnknownTarget, null);

            if (IsRemembered(hit.Attacker, hit.TargetUniqueId, hit.OperationId))
                return Answer(HitVerdict.Duplicate, HitRefusal.None, target, false, 0UL);

            if (target.Dead)
                return Refuse(HitRefusal.DeadTarget, target);

            if (!IsFinite(now))
                return Refuse(HitRefusal.InvalidTime, target);

            if (!IsFinite(hit.DamageClaim))
                return Refuse(HitRefusal.NonFiniteDamage, target);

            if (hit.DamageClaim <= 0f || hit.DamageClaim > target.MaxHp)
                return Refuse(HitRefusal.DamageOutOfBound, target);

            if (!TakeCadence(hit.Attacker, hit.TargetUniqueId, now))
                return Refuse(HitRefusal.CadenceExceeded, target);

            RememberOperation(hit.Attacker, hit.TargetUniqueId, hit.OperationId);
            target.Hp = Math.Max(0f, target.Hp - hit.DamageClaim);
            target.Revision++;
            bool died = target.Hp <= 0f;
            if (died)
                target.Dead = true;

            HitResult result = Answer(HitVerdict.Applied, HitRefusal.None, target, died, died ? hit.Attacker : 0UL);
            result.DropSetIssued = died;
            result.Unplaced = !hit.PositionsMeasured;
            if (hit.PositionsMeasured)
            {
                double deltaX = (double)hit.AttackerX - hit.TargetX;
                double deltaY = (double)hit.AttackerY - hit.TargetY;
                double range = MaximumRange;
                result.RangeObserved = IsFinite(hit.AttackerX) && IsFinite(hit.AttackerY) &&
                    IsFinite(hit.TargetX) && IsFinite(hit.TargetY) &&
                    (deltaX * deltaX) + (deltaY * deltaY) > range * range;
            }

            return result;
        }

        // Counts an accepted hit in the attacker's window on this target.
        // Times older than the window are dropped first. Refused when full.
        private bool TakeCadence(ulong attacker, long target, float now)
        {
            if (!cadence.TryGetValue(attacker, out Dictionary<long, List<float>> perTarget))
            {
                perTarget = new Dictionary<long, List<float>>();
                cadence[attacker] = perTarget;
            }

            if (!perTarget.TryGetValue(target, out List<float> times))
            {
                times = new List<float>(MaximumHitsPerWindow);
                perTarget[target] = times;
            }

            times.RemoveAll(time => now - time >= CadenceWindowSeconds);
            if (times.Count >= MaximumHitsPerWindow)
                return false;

            times.Add(now);
            return true;
        }

        private bool IsRemembered(ulong attacker, long target, ulong operation)
        {
            return operations.TryGetValue(attacker, out Dictionary<OperationSlot, LinkedListNode<OperationRecord>> slots) &&
                slots.ContainsKey(new OperationSlot(target, operation));
        }

        private void RememberOperation(ulong attacker, long target, ulong operation)
        {
            if (rememberedOperations >= MaximumRememberedOperations)
            {
                OperationRecord oldest = operationOrder.First.Value;
                ForgetOperation(oldest.Attacker, oldest.Target, oldest.Operation);
            }

            if (!operations.TryGetValue(attacker, out Dictionary<OperationSlot, LinkedListNode<OperationRecord>> slots))
            {
                slots = new Dictionary<OperationSlot, LinkedListNode<OperationRecord>>();
                operations[attacker] = slots;
            }

            var record = new OperationRecord { Attacker = attacker, Target = target, Operation = operation };
            slots[new OperationSlot(target, operation)] = operationOrder.AddLast(record);
            rememberedOperations++;
        }

        private void ForgetOperation(ulong attacker, long target, ulong operation)
        {
            if (!operations.TryGetValue(attacker, out Dictionary<OperationSlot, LinkedListNode<OperationRecord>> slots))
                return;

            var slot = new OperationSlot(target, operation);
            if (!slots.TryGetValue(slot, out LinkedListNode<OperationRecord> node))
                return;

            slots.Remove(slot);
            operationOrder.Remove(node);
            rememberedOperations--;
            if (slots.Count == 0)
                operations.Remove(attacker);
        }

        private static HitResult Refuse(HitRefusal refusal, Target target)
        {
            return Answer(HitVerdict.Refused, refusal, target, false, 0UL);
        }

        private static HitResult Answer(HitVerdict verdict, HitRefusal refusal, Target target, bool died, ulong killer)
        {
            return new HitResult
            {
                Verdict = verdict,
                Refusal = refusal,
                Revision = target != null ? target.Revision : 0UL,
                Hp = target != null ? target.Hp : 0f,
                HasTargetState = target != null,
                Died = died,
                DropSetIssued = false,
                Killer = killer
            };
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static bool IsPositiveFinite(float value)
        {
            return IsFinite(value) && value > 0f;
        }
    }

    /// <summary>
    /// The holder's judgment of one admitted intent. The target is the holder's own native mob, tracked by its
    /// unique id on the holder. The hit goes through the same arbitration model as a host's hit (cadence, duplicate
    /// operation, damage bounds, dead target). Positions are not measured, so no reach check runs, as for every
    /// unplaced hit today.
    /// </summary>
    internal static class DungeonFloorHitJudgment
    {
        internal static HitResult Judge(HitArbitrationModel model, long uniqueId, float hp, float maxHp,
            ulong attacker, ulong operation, ulong incarnation, float damage, float now)
        {
            if (model == null || uniqueId <= 0L)
                return Refused(HitRefusal.UnknownTarget);
            if (!(hp > 0f))
                return Refused(HitRefusal.DeadTarget);

            if (model.TryRead(uniqueId, out _, out _, out _, out bool dead))
            {
                if (dead || !model.SetCanonicalHp(uniqueId, hp))
                    return Refused(HitRefusal.DeadTarget);
            }
            else if (!model.AddTarget(uniqueId, hp, maxHp))
            {
                return Refused(model.TargetCount >= HitArbitrationModel.MaximumTargets
                    ? HitRefusal.TargetLimit
                    : HitRefusal.UnknownTarget);
            }

            return model.Apply(new HitIntent
            {
                Attacker = attacker,
                OperationId = operation,
                Incarnation = incarnation,
                AttackerPresent = true,
                TargetUniqueId = uniqueId,
                DamageClaim = damage,
                PositionsMeasured = false,
                AttackerX = 0f,
                AttackerY = 0f,
                TargetX = 0f,
                TargetY = 0f
            }, now);
        }

        private static HitResult Refused(HitRefusal refusal)
        {
            return new HitResult
            {
                Verdict = HitVerdict.Refused,
                Refusal = refusal,
                Revision = 0UL,
                Hp = 0f,
                Died = false,
                Killer = 0UL
            };
        }
    }
}
