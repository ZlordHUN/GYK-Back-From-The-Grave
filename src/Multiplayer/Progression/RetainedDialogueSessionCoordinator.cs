using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One captured active world, used when admitting a dialogue owner.</summary>
    internal sealed class RetainedDialogueWorldSnapshot
    {
        internal RetainedDialogueWorldSnapshot(
            object worldNamespace,
            ulong generation,
            bool isActive)
        {
            WorldNamespace = worldNamespace;
            Generation = generation;
            IsActive = isActive;
        }

        internal object WorldNamespace { get; }
        internal ulong Generation { get; }
        internal bool IsActive { get; }
    }

    /// <summary>
    /// Production receive/projection seam for retained dialogue owners. Actor,
    /// admission, world and native UI decisions remain injected by the runtime;
    /// this class owns the exact Bind/Find/Release/projection sequence exercised
    /// by the boundary harness.
    /// </summary>
    internal sealed class RetainedDialogueSessionCoordinator
    {
        private readonly RetainedDialoguePresentationAdapter presentation;
        private readonly Func<object, PeerSessionKey> getOwner;
        private readonly Func<object, bool> isActorCurrent;
        private readonly Func<object, object, bool> isSameActor;
        private readonly Func<RetainedDialogueWorldSnapshot> captureWorld;
        private readonly Func<object, ulong, bool, bool> isWorldCurrent;
        private readonly Func<ulong, bool> isOwnerHost;
        private readonly Action<RetainedDialogueRecord> projectSelected;

        internal RetainedDialogueSessionCoordinator(
            Func<object, PeerSessionKey> getOwner,
            Func<object, bool> isActorCurrent,
            Func<object, object, bool> isSameActor,
            Func<RetainedDialogueWorldSnapshot> captureWorld,
            Func<object, ulong, bool, bool> isWorldCurrent,
            Func<ulong, bool> isOwnerHost,
            IRetainedDialoguePresentationSink sink,
            Action<RetainedDialogueRecord> projectSelected,
            Action<RetainedDialogueRecord> detachExactRuntimeState = null)
        {
            this.getOwner = getOwner ?? throw new ArgumentNullException(nameof(getOwner));
            this.isActorCurrent = isActorCurrent ?? throw new ArgumentNullException(nameof(isActorCurrent));
            this.isSameActor = isSameActor ?? throw new ArgumentNullException(nameof(isSameActor));
            this.captureWorld = captureWorld ?? throw new ArgumentNullException(nameof(captureWorld));
            this.isWorldCurrent = isWorldCurrent ?? throw new ArgumentNullException(nameof(isWorldCurrent));
            this.isOwnerHost = isOwnerHost ?? throw new ArgumentNullException(nameof(isOwnerHost));
            this.projectSelected = projectSelected ?? throw new ArgumentNullException(nameof(projectSelected));
            presentation = new RetainedDialoguePresentationAdapter(
                getOwner,
                isActorCurrent,
                isSameActor,
                isWorldCurrent,
                sink,
                detachExactRuntimeState);
        }

        internal RetainedDialoguePresentationAdapter Presentation => presentation;
        internal RetainedDialogueRecord Selected => presentation.Selected;

        internal RetainedDialogueRecord Find(object actor) => presentation.Find(actor);

        internal RetainedDialogueRecord FindBySteamId(ulong steamId) =>
            presentation.FindBySteamId(steamId);

        internal RetainedDialogueRecord Bind(
            object actor,
            string target,
            bool replaceCurrent = false)
        {
            string normalizedTarget = string.IsNullOrEmpty(target)
                ? "implicit-dialogue"
                : target;
            if (actor == null || !isActorCurrent(actor))
                return null;

            PeerSessionKey owner = getOwner(actor);
            if (!owner.IsValid || owner.SteamId == 0UL)
                return null;

            RetainedDialogueRecord current = presentation.Find(actor);
            if (current != null &&
                (!replaceCurrent || string.Equals(
                    current.Target,
                    normalizedTarget,
                    StringComparison.Ordinal)))
            {
                return current;
            }

            RetainedDialogueWorldSnapshot world = captureWorld();
            if (world == null || !world.IsActive || world.WorldNamespace == null ||
                world.Generation == 0UL ||
                !isWorldCurrent(world.WorldNamespace, world.Generation, true))
            {
                return null;
            }

            RetainedDialogueOutcome outcome = presentation.TryBegin(
                actor,
                world.WorldNamespace,
                world.Generation,
                true,
                isOwnerHost(owner.SteamId),
                normalizedTarget,
                out RetainedDialogueRecord record);
            if (outcome != RetainedDialogueOutcome.Accepted &&
                outcome != RetainedDialogueOutcome.Duplicate)
            {
                return null;
            }

            ReconcileAndProject();
            return record != null && presentation.IsCurrent(record)
                ? record
                : null;
        }

        internal RetainedDialogueRecord GetCurrent(object actor)
        {
            return actor == null || !isActorCurrent(actor)
                ? null
                : presentation.Find(actor);
        }

        internal bool ReleaseExactActor(object actor)
        {
            RetainedDialogueRecord record = presentation.FindExactActor(actor);
            return Release(record);
        }

        internal bool Release(RetainedDialogueRecord exactLifetime)
        {
            if (exactLifetime == null || !presentation.Release(exactLifetime))
                return false;
            ReconcileAndProject();
            return true;
        }

        internal bool SelectIfVacant(RetainedDialogueRecord record)
        {
            bool selected = presentation.SelectExact(record);
            ReconcileAndProject();
            return selected;
        }

        internal RetainedDialogueRecord ReconcileAndProject()
        {
            presentation.Reconcile();
            RetainedDialogueRecord selected = presentation.Selected;
            if (selected != null && !presentation.IsCurrent(selected))
                selected = null;
            projectSelected(selected);
            return selected;
        }

        internal void Reset()
        {
            presentation.Reset();
            projectSelected(null);
        }
    }
}
