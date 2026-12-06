using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded metadata for one remote NPC observation. The opaque actor,
    /// world, save and target references are captured by the receive seam and
    /// must be revalidated by the caller before any native mutation.
    /// </summary>
    internal sealed class RetainedNpcObservationRecord
    {
        internal const int MaxTagLength = 128;
        internal const int MaxObjectIdLength = 128;
        internal const int MaxZoneIdLength = 96;

        internal RetainedNpcObservationRecord(
            PeerSessionKey owner,
            object actorContext,
            ulong authenticatedSenderSteamId,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity,
            object targetIdentity,
            string tag,
            string objectId,
            float x,
            float y,
            float z,
            string originZoneId,
            bool hasScope,
            bool isDonkey,
            float receivedAt)
        {
            Owner = owner;
            ActorContext = actorContext;
            AuthenticatedSenderSteamId = authenticatedSenderSteamId;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            SaveIdentity = saveIdentity;
            TargetIdentity = targetIdentity;
            Tag = tag;
            ObjectId = objectId;
            X = x;
            Y = y;
            Z = z;
            OriginZoneId = originZoneId;
            HasScope = hasScope;
            IsDonkey = isDonkey;
            ReceivedAt = receivedAt;
        }

        internal PeerSessionKey Owner { get; }
        internal object ActorContext { get; }
        internal ulong AuthenticatedSenderSteamId { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal object SaveIdentity { get; }
        internal object TargetIdentity { get; private set; }
        internal string Tag { get; }
        internal string ObjectId { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
        internal string OriginZoneId { get; }
        internal bool HasScope { get; }
        internal bool IsDonkey { get; }
        internal float ReceivedAt { get; }
        internal float JoinX { get; private set; }
        internal float JoinY { get; private set; }
        internal float JoinZ { get; private set; }
        internal byte Facing { get; private set; }
        internal bool HasJoinPosition { get; private set; }

        internal float ActivationX => HasJoinPosition ? JoinX : X;
        internal float ActivationY => HasJoinPosition ? JoinY : Y;
        internal float ActivationZ => HasJoinPosition ? JoinZ : Z;

        internal bool RetainWalk(float x, float y, float z, byte facing)
        {
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z) ||
                Math.Abs(x) > 1000000f || Math.Abs(y) > 1000000f ||
                Math.Abs(z) > 1000000f)
            {
                return false;
            }

            JoinX = x;
            JoinY = y;
            JoinZ = z;
            Facing = facing;
            HasJoinPosition = true;
            return true;
        }

        internal bool TryPinTarget(object targetIdentity)
        {
            if (targetIdentity == null ||
                (TargetIdentity != null &&
                 !ReferenceEquals(TargetIdentity, targetIdentity)))
            {
                return false;
            }

            TargetIdentity = targetIdentity;
            return true;
        }

        internal bool HasSameTarget(RetainedNpcObservationRecord other)
        {
            return other != null &&
                ReferenceEquals(TargetIdentity, other.TargetIdentity) &&
                string.Equals(Tag, other.Tag, StringComparison.Ordinal) &&
                string.Equals(ObjectId, other.ObjectId, StringComparison.Ordinal);
        }

        internal static bool IsValid(RetainedNpcObservationRecord record)
        {
            return record != null && record.Owner.IsValid &&
                record.ActorContext != null &&
                record.Owner.SteamId != 0UL &&
                record.AuthenticatedSenderSteamId != 0UL &&
                record.WorldNamespace != null && record.WorldGeneration != 0UL &&
                record.SaveIdentity != null &&
                IsBounded(record.Tag, MaxTagLength) &&
                IsBounded(record.ObjectId, MaxObjectIdLength) &&
                IsBounded(record.OriginZoneId, MaxZoneIdLength) &&
                IsFinite(record.X) && IsFinite(record.Y) &&
                IsFinite(record.Z) &&
                Math.Abs(record.X) <= 1000000f &&
                Math.Abs(record.Y) <= 1000000f &&
                Math.Abs(record.Z) <= 1000000f &&
                IsFinite(record.ReceivedAt) && record.ReceivedAt >= 0f;
        }

        private static bool IsBounded(string value, int maximum)
        {
            return value != null && value.Length <= maximum;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }

    /// <summary>
    /// Passive retained-owner liveness. The resolver callback must capture from
    /// the production registry; matching numeric admission stamps in another
    /// registry is never enough. This deliberately does not enter an actor
    /// scope, so observing B remains possible while an unrelated A scope is
    /// current on the receive thread.
    /// </summary>
    internal static class RetainedNpcActorAdmission
    {
        internal static bool IsCurrent(
            CharacterActorContext actor,
            ulong expectedSteamId,
            Func<ulong, CharacterActorContext> resolveCurrentActor)
        {
            if (actor == null || expectedSteamId == 0UL ||
                actor.SteamId != expectedSteamId ||
                resolveCurrentActor == null ||
                !actor.TryResume(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                handle == null || handle.SteamId != expectedSteamId)
            {
                return false;
            }

            CharacterActorContext current = resolveCurrentActor(expectedSteamId);
            return current != null && actor.IsSameCurrentAdmissionAs(current);
        }
    }

    /// <summary>
    /// Owner-exact receive, promotion and terminal lifetime for competing NPC
    /// observations. Promotion removes the chosen record before returning it to
    /// the native caller, so callbacks cannot retry partial effects or remove a
    /// reentrant successor.
    /// </summary>
    internal sealed class RetainedNpcObservationCoordinator
    {
        internal const int MaxRecords = 8;

        private readonly List<RetainedNpcObservationRecord> records =
            new List<RetainedNpcObservationRecord>(MaxRecords);

        internal int Count => records.Count;

        internal bool TryRetain(
            RetainedNpcObservationRecord candidate,
            float now,
            float maximumAge,
            Predicate<RetainedNpcObservationRecord> isCurrent,
            out bool duplicate)
        {
            duplicate = false;
            if (!RetainedNpcObservationRecord.IsValid(candidate) ||
                !IsFinite(now) || now < candidate.ReceivedAt ||
                !IsFinite(maximumAge) || maximumAge <= 0f ||
                isCurrent == null)
            {
                return false;
            }

            Prune(now, maximumAge, isCurrent);
            if (!isCurrent(candidate))
                return false;

            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord existing = snapshot[i];
                if (!ContainsExact(existing))
                    continue;
                if (existing.Owner != candidate.Owner)
                    continue;

                duplicate = existing.HasSameTarget(candidate);
                return duplicate;
            }

            // Currentness callbacks can synchronously receive a successor.
            // Recheck the exact owner and capacity after the callback before
            // publishing this candidate.
            if (!isCurrent(candidate) || records.Count >= MaxRecords)
                return false;

            for (int i = 0; i < records.Count; i++)
            {
                RetainedNpcObservationRecord existing = records[i];
                if (existing.Owner != candidate.Owner)
                    continue;
                duplicate = existing.HasSameTarget(candidate);
                return duplicate;
            }

            records.Add(candidate);
            return true;
        }

        internal RetainedNpcObservationRecord TakeBestEligible(
            float now,
            float maximumAge,
            float localX,
            float localY,
            Predicate<RetainedNpcObservationRecord> isCurrent,
            Predicate<RetainedNpcObservationRecord> isEligible)
        {
            if (!IsFinite(now) || !IsFinite(maximumAge) || maximumAge <= 0f ||
                !IsFinite(localX) || !IsFinite(localY) ||
                isCurrent == null || isEligible == null)
            {
                return null;
            }

            Prune(now, maximumAge, isCurrent);
            RetainedNpcObservationRecord selected = null;
            double selectedDistance = double.MaxValue;
            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                if (!ContainsExact(candidate) || !isCurrent(candidate) ||
                    !isEligible(candidate))
                {
                    continue;
                }

                double dx = candidate.ActivationX - localX;
                double dy = candidate.ActivationY - localY;
                double distance = dx * dx + dy * dy;
                if (distance < selectedDistance)
                {
                    selected = candidate;
                    selectedDistance = distance;
                }
            }

            // Consume the exact lifetime before returning to the callback-capable
            // native promotion path. A reentrant receive may add a successor
            // with the same owner while that path runs.
            if (selected == null || !ContainsExact(selected) ||
                !isCurrent(selected) || !isEligible(selected) ||
                !ContainsExact(selected) || !RemoveExact(selected))
                return null;
            return selected;
        }

        internal bool TryGetOwner(
            ulong steamId,
            Predicate<RetainedNpcObservationRecord> isCurrent,
            out RetainedNpcObservationRecord record)
        {
            record = null;
            if (steamId == 0UL || isCurrent == null)
                return false;

            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                if (candidate.Owner.SteamId == steamId &&
                    isCurrent(candidate) && ContainsExact(candidate))
                {
                    record = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True only when a current owned interaction names the NPC and none of
        /// the interactions that name it belongs to <paramref name="senderSteamId"/>.
        /// An interaction names the NPC by its resolved target, or, when it never
        /// resolved one, by its object id. False when no current interaction names
        /// it (an ambient line) and when the sender owns one that does.
        /// </summary>
        internal bool IsNamedNpcOwnedByAnother(
            object speakerIdentity,
            string speakerObjectId,
            ulong senderSteamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            if (speakerIdentity == null || senderSteamId == 0UL || isCurrent == null)
                return false;

            bool named = false;
            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                if (!NamesNpc(candidate, speakerIdentity, speakerObjectId) ||
                    !isCurrent(candidate) || !ContainsExact(candidate))
                {
                    continue;
                }

                if (candidate.Owner.SteamId == senderSteamId)
                    return false;
                named = true;
            }

            return named;
        }

        private static bool NamesNpc(
            RetainedNpcObservationRecord record,
            object speakerIdentity,
            string speakerObjectId)
        {
            if (record.TargetIdentity != null)
                return object.ReferenceEquals(record.TargetIdentity, speakerIdentity);

            return !string.IsNullOrEmpty(speakerObjectId) &&
                record.ObjectId == speakerObjectId;
        }

        internal bool RetireExactTarget(
            ulong steamId,
            string tag,
            string objectId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            if (steamId == 0UL || tag == null || objectId == null ||
                isCurrent == null)
            {
                return false;
            }

            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                if (candidate.Owner.SteamId == steamId &&
                    string.Equals(candidate.Tag, tag, StringComparison.Ordinal) &&
                    string.Equals(candidate.ObjectId, objectId, StringComparison.Ordinal) &&
                    isCurrent(candidate) && ContainsExact(candidate) &&
                    RemoveExact(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        internal int RetireOwner(ulong steamId)
        {
            if (steamId == 0UL)
                return 0;

            int removed = 0;
            for (int i = records.Count - 1; i >= 0; i--)
            {
                if (records[i].Owner.SteamId == steamId)
                {
                    records.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        /// <summary>
        /// Removes every record whose owner key the caller does not recognise as
        /// a current admission. The hub's stale sweep uses this; it judges the
        /// owner key only and does not need the actor or world checks.
        /// </summary>
        internal int RetireOwnersNotCurrent(Func<PeerSessionKey, bool> isCurrentOwner)
        {
            if (isCurrentOwner == null)
                return 0;

            int removed = 0;
            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (!isCurrentOwner(snapshot[i].Owner) && RemoveExact(snapshot[i]))
                    removed++;
            }
            return removed;
        }

        internal bool RetireExact(RetainedNpcObservationRecord expected)
        {
            return expected != null && RemoveExact(expected);
        }

        internal bool IsRetainedExact(RetainedNpcObservationRecord expected)
        {
            return expected != null && ContainsExact(expected);
        }

        internal int RetireDepartedPeer(
            ulong steamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            if (steamId == 0UL || isCurrent == null)
                return 0;

            int removed = 0;
            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                if ((candidate.Owner.SteamId == steamId ||
                     candidate.AuthenticatedSenderSteamId == steamId) &&
                    !isCurrent(candidate) && RemoveExact(candidate))
                {
                    removed++;
                }
            }
            return removed;
        }

        internal int Prune(
            float now,
            float maximumAge,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            if (!IsFinite(now) || !IsFinite(maximumAge) || maximumAge <= 0f ||
                isCurrent == null)
            {
                return 0;
            }

            int removed = 0;
            RetainedNpcObservationRecord[] snapshot = records.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                RetainedNpcObservationRecord candidate = snapshot[i];
                float age = now - candidate.ReceivedAt;
                bool stale = !IsFinite(age) || age < 0f || age > maximumAge ||
                    !isCurrent(candidate);
                if (stale && RemoveExact(candidate))
                    removed++;
            }

            return removed;
        }

        internal void Clear() => records.Clear();

        private bool ContainsExact(RetainedNpcObservationRecord expected)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (ReferenceEquals(records[i], expected))
                    return true;
            }
            return false;
        }

        private bool RemoveExact(RetainedNpcObservationRecord expected)
        {
            for (int i = records.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(records[i], expected))
                {
                    records.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
