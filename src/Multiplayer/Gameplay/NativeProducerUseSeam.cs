using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The state one patch invocation of <c>WorldGameObject.UseItemFromInventory</c>
    /// carries from its prefix to its postfix and finalizer.
    /// </summary>
    internal sealed class NativeProducerUseAttribution
    {
        internal NativeProducerScope Scope;
    }

    /// <summary>
    /// Observe-only producer attribution of the item uses the local player runs: the
    /// used item is the operation's definition and its one consumed unit, and the
    /// drops the use creates (<c>drop_on_use</c>, or a script it runs) are bound to
    /// it by the drop seam while it is open. The record also names the object that
    /// used the item (the local player's own object, the only user attributed), as
    /// ids captured when the use begins. It cannot refuse, defer or change a
    /// use: every read is guarded and a failure is a null state the patch ignores.
    /// </summary>
    internal static class NativeProducerUseSeam
    {
        internal static NativeProducerUseAttribution Begin(WorldGameObject user, Item item)
        {
            try
            {
                // Only the local player's own use is a local operation; the game
                // would log and return for a null, unusable or absent item, so no
                // operation ran for those and none is opened.
                if (user == null || item == null || string.IsNullOrEmpty(item.id) ||
                    !ReferenceEquals(user, MainGame.me?.player))
                    return null;
                ItemDefinition definition = item.definition;
                if (definition == null || !definition.can_be_used) return null;

                NativeProducerStack[] consumed = definition.stay_on_use
                    ? null
                    : new[] { new NativeProducerStack(item.id, 1) };
                NativeProducerScope scope = NativeProducerAttribution.Begin(
                    NativeProducerKind.ItemUse, item.id, playerInitiated: true, consumed: consumed,
                    parameterEffects: null, source: SourceOfUser(user),
                    startLink: default(NativeProducerStartLink));
                return scope == null ? null : new NativeProducerUseAttribution { Scope = scope };
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The object that used the item, as ids: the local player's own object, the
        // only user this seam attributes. A read that fails names no source.
        private static NativeProducerOperationSource SourceOfUser(WorldGameObject user)
        {
            try
            {
                return new NativeProducerOperationSource(user.obj_id, user.unique_id);
            }
            catch (Exception)
            {
                return default(NativeProducerOperationSource);
            }
        }

        internal static void Finish(NativeProducerUseAttribution state, bool ranOriginal)
        {
            NativeProducerScope scope = state?.Scope;
            if (scope == null) return;
            state.Scope = null;
            try
            {
                // A deferred use (the host validates it first) never ran natively here;
                // the later approved call is the operation that runs and is attributed.
                if (!ranOriginal) scope.Discard();
                else scope.Close(NativeProducerOutcome.Completed);
            }
            catch (Exception)
            {
                // Observation only.
            }
        }

        internal static void Abort(NativeProducerUseAttribution state)
        {
            NativeProducerScope scope = state?.Scope;
            if (scope == null) return;
            state.Scope = null;
            try
            {
                scope.Close(NativeProducerOutcome.Aborted);
            }
            catch (Exception)
            {
                // Observation only: the game's exception is what must propagate.
            }
        }
    }
}
