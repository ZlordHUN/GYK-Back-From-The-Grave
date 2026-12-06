using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Exact identity for one read-only native answer presentation. Owner and
    /// generation are not sufficient by themselves: the actor admission and the
    /// exact GUI instance are part of the lifetime as well.
    /// </summary>
    internal sealed class RemoteDialoguePresentationLease
    {
        internal RemoteDialoguePresentationLease(
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePresentation)
        {
            OwnerSteamId = ownerSteamId;
            Actor = actor;
            Generation = generation;
            NativePresentation = nativePresentation;
        }

        internal ulong OwnerSteamId { get; }
        internal object Actor { get; }
        internal ulong Generation { get; }
        internal object NativePresentation { get; }
    }

    /// <summary>
    /// Tracks the singleton native observer menu without making the menu itself
    /// an owner store. Retiring requires either the exact lease token or all of
    /// its actor/menu identity, so stale cleanup cannot close a successor.
    /// </summary>
    internal sealed class RemoteDialoguePresentationLifetime
    {
        private readonly Func<object, object, bool> isSameActor;
        private RemoteDialoguePresentationLease current;

        internal RemoteDialoguePresentationLifetime(
            Func<object, object, bool> isSameActor)
        {
            this.isSameActor = isSameActor ??
                throw new ArgumentNullException(nameof(isSameActor));
        }

        internal RemoteDialoguePresentationLease Current => current;

        internal RemoteDialoguePresentationLease Publish(
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePresentation)
        {
            if (ownerSteamId == 0UL || actor == null || generation == 0UL ||
                nativePresentation == null)
            {
                return null;
            }

            current = new RemoteDialoguePresentationLease(
                ownerSteamId,
                actor,
                generation,
                nativePresentation);
            return current;
        }

        internal bool IsCurrent(
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePresentation)
        {
            return Matches(
                current,
                ownerSteamId,
                actor,
                generation,
                nativePresentation);
        }

        internal bool TryRetireExact(
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePresentation,
            out RemoteDialoguePresentationLease retired)
        {
            retired = current;
            if (!Matches(
                    retired,
                    ownerSteamId,
                    actor,
                    generation,
                    nativePresentation))
            {
                retired = null;
                return false;
            }

            current = null;
            return true;
        }

        internal bool TryRetire(
            RemoteDialoguePresentationLease exactLease)
        {
            if (exactLease == null || !ReferenceEquals(current, exactLease))
                return false;
            current = null;
            return true;
        }

        internal bool TryRetireNativePresentation(
            object nativePresentation,
            out RemoteDialoguePresentationLease retired)
        {
            retired = current;
            if (retired == null || nativePresentation == null ||
                !ReferenceEquals(retired.NativePresentation, nativePresentation))
            {
                retired = null;
                return false;
            }

            current = null;
            return true;
        }

        internal void Reset()
        {
            current = null;
        }

        private bool Matches(
            RemoteDialoguePresentationLease lease,
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePresentation)
        {
            return lease != null && ownerSteamId != 0UL && actor != null &&
                   generation != 0UL && nativePresentation != null &&
                   lease.OwnerSteamId == ownerSteamId &&
                   lease.Generation == generation &&
                   isSameActor(lease.Actor, actor) &&
                   ReferenceEquals(
                       lease.NativePresentation,
                       nativePresentation);
        }
    }
}
