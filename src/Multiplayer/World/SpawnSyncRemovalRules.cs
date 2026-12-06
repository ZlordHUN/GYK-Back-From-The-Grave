using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The native branch a building's removal takes (WorldGameObject.MarkForRemoval). Only the two immediate branches
    /// are host-decided; a timed removal craft stays native (decision 95, note EL).
    /// </summary>
    internal enum RemovalBranch : byte
    {
        Native = 0,
        ImmediatePlace = 1,
        ImmediateNoWork = 2
    }

    /// <summary>The facts MarkForRemoval reads, taken from the object and the game's removal definitions.</summary>
    internal struct RemovalReading
    {
        internal bool IsRemoving;
        internal bool RemoveDefinitionPresent;
        internal bool Locked;
        internal bool PlaceSuffix;
        internal bool PutDefinitionPresent;
        internal bool RemoveWithoutHpWork;
    }

    /// <summary>The facts a host checks a removal request against, in the order of <see cref="RemovalRules.DecideHost"/>.</summary>
    internal struct RemovalFacts
    {
        internal bool SenderAdmitted;
        internal bool Present;
        internal bool SharedTarget;
        internal bool RevisionMatches;
        internal bool DismantleOk;
        internal bool Immediate;
    }

    internal enum RemovalRefusal : byte
    {
        None = 0,
        Sender = 1,
        Gone = 2,
        Personal = 3,
        StaleRevision = 4,
        Dismantle = 5,
        NotImmediate = 6,
        Malformed = 7,
        /// <summary>A start of a removal that is already running, or a cancel of one that is not (decision 109).</summary>
        NotRemoving = 8
    }

    internal enum RemovalHostVerdict : byte
    {
        /// <summary>The host removes the object once and refunds its placement once, as ground drops.</summary>
        Apply = 0,
        /// <summary>A retry of an operation already applied: answered as done, with no second removal or refund.</summary>
        AlreadyDone = 1,
        Refused = 2
    }

    internal enum RemovalRequestRefusalCode : byte
    {
        /// <summary>The host's records could not prove who paid the craft the station runs.</summary>
        OwnershipNotProven = 1,
        HostRejected = 2,
        /// <summary>A host record names another player as the payer of the craft the station runs.</summary>
        ForeignPaidCraft = 3
    }

    internal sealed class PendingRemovalRequest
    {
        internal long OpId;
        internal float DeadlineAt = 0f;
        internal object Target;
        internal uint Incarnation;
        internal ulong ActorSteamId;
        internal object SyncOperation;
    }

    internal static class RemovalRefusalPolicy
    {
        /// <summary>Consumes only the exact current request, leaving a newer request at the same uid untouched.</summary>
        internal static bool TryConsume(IDictionary<long, PendingRemovalRequest> pending,
            long opId, long uniqueId, uint incarnation, ulong localActor, object target,
            bool worldAndSessionCurrent, bool targetCurrent)
        {
            if (pending == null || opId <= 0L || uniqueId <= 0L || incarnation == 0U || target == null ||
                !worldAndSessionCurrent || !targetCurrent ||
                !pending.TryGetValue(uniqueId, out PendingRemovalRequest request) || request == null ||
                request.OpId != opId || request.Incarnation != incarnation || request.ActorSteamId != localActor ||
                !ReferenceEquals(request.Target, target))
                return false;
            if (!pending.TryGetValue(uniqueId, out PendingRemovalRequest current) || !ReferenceEquals(current, request))
                return false;
            pending.Remove(uniqueId);
            return true;
        }
    }

    internal static class RemovalRefusalFrameCodec
    {
        internal const byte Version = 1;
        internal const int BodyBytes = sizeof(byte) + sizeof(long) + sizeof(long) + sizeof(uint) + sizeof(byte);

        internal static void Write(BinaryWriter writer, long opId, long uniqueId, uint incarnation,
            RemovalRequestRefusalCode refusal)
        {
            if (writer == null || opId <= 0L || uniqueId <= 0L || incarnation == 0U ||
                !IsKnown(refusal)) throw new ArgumentException("Invalid removal refusal frame.");
            writer.Write(Version);
            writer.Write(opId);
            writer.Write(uniqueId);
            writer.Write(incarnation);
            writer.Write((byte)refusal);
        }

        internal static bool TryRead(BinaryReader reader, out long opId, out long uniqueId,
            out uint incarnation, out RemovalRequestRefusalCode refusal)
        {
            opId = 0L;
            uniqueId = 0L;
            incarnation = 0U;
            refusal = 0;
            if (reader == null || reader.BaseStream == null || reader.BaseStream.Length - reader.BaseStream.Position < BodyBytes)
                return false;
            byte version = reader.ReadByte();
            long parsedOpId = reader.ReadInt64();
            long parsedUniqueId = reader.ReadInt64();
            uint parsedIncarnation = reader.ReadUInt32();
            byte parsedRefusal = reader.ReadByte();
            if (version != Version || parsedOpId <= 0L || parsedUniqueId <= 0L || parsedIncarnation == 0U ||
                !IsKnown((RemovalRequestRefusalCode)parsedRefusal)) return false;
            opId = parsedOpId;
            uniqueId = parsedUniqueId;
            incarnation = parsedIncarnation;
            refusal = (RemovalRequestRefusalCode)parsedRefusal;
            return true;
        }

        private static bool IsKnown(RemovalRequestRefusalCode refusal) =>
            refusal == RemovalRequestRefusalCode.OwnershipNotProven || refusal == RemovalRequestRefusalCode.HostRejected ||
            refusal == RemovalRequestRefusalCode.ForeignPaidCraft;
    }

    internal enum RemovalMemberAction : byte
    {
        /// <summary>The native branch runs locally (a shared-free object or a timed removal).</summary>
        Native = 0,
        /// <summary>The native branch is skipped and a request is sent to the host.</summary>
        Send = 1,
        /// <summary>A request for this object is still waiting for the host; nothing is sent again.</summary>
        Hold = 2,
        /// <summary>The native branch is skipped and nothing is sent (the object is gone, or it names no incarnation).</summary>
        Skip = 3
    }

    /// <summary>
    /// The host's record of applied removals, keyed by sender and operation id. It has the scope of the placement
    /// intent ledger: per sender, and cleared when the sync session is enabled or disabled. It is bounded: the oldest
    /// record of a sender, then the oldest record overall, is dropped first. A dropped record is safe because the
    /// target is gone once applied, so a late retry is refused as gone.
    /// </summary>
    internal sealed class RemovalLedger
    {
        private readonly Dictionary<ulong, Dictionary<long, long>> bySender = new Dictionary<ulong, Dictionary<long, long>>();
        private readonly List<KeyValuePair<ulong, long>> order = new List<KeyValuePair<ulong, long>>();

        internal int Count => order.Count;

        internal bool TryGetTarget(ulong sender, long opId, out long uniqueId)
        {
            uniqueId = 0L;
            return bySender.TryGetValue(sender, out Dictionary<long, long> entries) && entries.TryGetValue(opId, out uniqueId);
        }

        internal void Record(ulong sender, long opId, long uniqueId)
        {
            if (TryGetTarget(sender, opId, out _)) return;
            if (!bySender.TryGetValue(sender, out Dictionary<long, long> entries))
            {
                entries = new Dictionary<long, long>();
                bySender[sender] = entries;
            }
            entries[opId] = uniqueId;
            order.Add(new KeyValuePair<ulong, long>(sender, opId));

            while (entries.Count > RemovalRules.MaxRecordsPerSender)
            {
                int index = order.FindIndex(pair => pair.Key == sender);
                Forget(order[index]);
            }
            while (order.Count > RemovalRules.MaxRecords)
                Forget(order[0]);
        }

        /// <summary>A departed member's applied removals are forgotten with it (SpawnSync.OnPeerLeftLobby).</summary>
        internal void ForgetSender(ulong sender)
        {
            if (!bySender.Remove(sender)) return;
            order.RemoveAll(pair => pair.Key == sender);
        }

        internal void Clear()
        {
            bySender.Clear();
            order.Clear();
        }

        private void Forget(KeyValuePair<ulong, long> pair)
        {
            order.Remove(pair);
            if (bySender.TryGetValue(pair.Key, out Dictionary<long, long> entries))
            {
                entries.Remove(pair.Value);
                if (entries.Count == 0) bySender.Remove(pair.Key);
            }
        }
    }

    /// <summary>
    /// Decision 95 (K-Q2): a building's immediate removal is decided on the host and refunded once as ground drops
    /// through the shared drop path. The rules below are pure; the native calls live in SpawnSync.Removal.cs.
    /// </summary>
    internal static class RemovalRules
    {
        internal const int MaxRecordsPerSender = 64;
        internal const int MaxRecords = 256;
        internal const float MemberWaitSeconds = 5f;
        internal const string PlaceSuffix = "_place";

        /// <summary>
        /// The branch MarkForRemoval takes. A removal already in progress, a missing or locked dismantle definition
        /// and a "_place" object without its put definition all stay native, as the game runs them.
        /// </summary>
        internal static RemovalBranch Classify(RemovalReading reading)
        {
            if (reading.IsRemoving || !reading.RemoveDefinitionPresent || reading.Locked) return RemovalBranch.Native;
            if (reading.PlaceSuffix)
                return reading.PutDefinitionPresent ? RemovalBranch.ImmediatePlace : RemovalBranch.Native;
            return reading.RemoveWithoutHpWork ? RemovalBranch.ImmediateNoWork : RemovalBranch.Native;
        }

        internal static bool DismantleRuleHolds(RemovalReading reading) =>
            reading.RemoveDefinitionPresent && !reading.Locked;

        internal static bool IsImmediate(RemovalBranch branch) => branch != RemovalBranch.Native;

        /// <summary>
        /// The member's order: a shared, immediate removal is sent and the native branch is skipped, so the member
        /// never refunds or destroys locally. A timed or personal object keeps the native branch.
        /// </summary>
        internal static RemovalMemberAction DecideMember(bool present, bool sharedTarget, bool immediate, bool hasIncarnation, bool pending)
        {
            if (!present) return RemovalMemberAction.Skip;
            if (!sharedTarget || !immediate) return RemovalMemberAction.Native;
            if (!hasIncarnation) return RemovalMemberAction.Skip;
            return pending ? RemovalMemberAction.Hold : RemovalMemberAction.Send;
        }

        /// <summary>Whether the native branch runs for a member's decision.</summary>
        internal static bool NativeRunsFor(RemovalMemberAction action) => action == RemovalMemberAction.Native;

        /// <summary>
        /// The host's order, first failing check wins: the sender is admitted; an operation already applied is answered
        /// as done (before any target check, so a retry after the removal is not refused as gone); the target exists;
        /// it is a shared object; it is at the expected revision (incarnation); the dismantle rule holds; the branch is
        /// immediate. Only Apply records the operation and only Apply may refund.
        /// </summary>
        internal static RemovalHostVerdict DecideHost(RemovalLedger ledger, ulong sender, long opId, long uniqueId,
            RemovalFacts facts, out RemovalRefusal refusal)
        {
            refusal = RemovalRefusal.None;
            if (!facts.SenderAdmitted) return Refuse(RemovalRefusal.Sender, out refusal);
            if (ledger.TryGetTarget(sender, opId, out long recorded))
            {
                if (recorded == uniqueId) return RemovalHostVerdict.AlreadyDone;
                return Refuse(RemovalRefusal.Malformed, out refusal);
            }
            if (!facts.Present) return Refuse(RemovalRefusal.Gone, out refusal);
            if (!facts.SharedTarget) return Refuse(RemovalRefusal.Personal, out refusal);
            if (!facts.RevisionMatches) return Refuse(RemovalRefusal.StaleRevision, out refusal);
            if (!facts.DismantleOk) return Refuse(RemovalRefusal.Dismantle, out refusal);
            if (!facts.Immediate) return Refuse(RemovalRefusal.NotImmediate, out refusal);

            ledger.Record(sender, opId, uniqueId);
            return RemovalHostVerdict.Apply;
        }

        private static RemovalHostVerdict Refuse(RemovalRefusal reason, out RemovalRefusal refusal)
        {
            refusal = reason;
            return RemovalHostVerdict.Refused;
        }
    }
}
