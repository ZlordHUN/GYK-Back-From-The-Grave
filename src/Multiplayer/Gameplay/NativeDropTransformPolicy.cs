using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Predicts what the game's own <c>DropResGameObject.Drop</c> does with an
    /// item on this machine, so a caller can drop an item only when the native
    /// call keeps it (unchanged, or replaced the one way the game replaces it)
    /// and can verify the result against the prediction.
    /// <para>
    /// The native call works in this order: an empty item or a technology point
    /// returns nothing; an item whose definition names <c>item_replace</c> is
    /// swapped for <c>new Item(replace_id, value)</c> when the local player has
    /// the definition's flag; a worker item is swapped for the worker's own
    /// on-ground item; the (possibly replaced) item's drop script runs and its
    /// <c>destroy_after_drop</c> flag ends the call with no drop; then a value
    /// above one is split by the stack rules.
    /// </para>
    /// <para>
    /// <c>ItemDefinition.item_replace</c> is a <c>[Serializable]</c> class
    /// field, so in the game it is never null: every shipped item carries a
    /// record, and only three name a replacement (the dark-curse organs). The
    /// presence of the record therefore means nothing; only its values do. This
    /// policy tests the same values the native call tests and never tests the
    /// field against null for a decision.
    /// </para>
    /// <para>
    /// The prediction reads parameters only. It changes nothing, runs no game
    /// script and never throws: anything unexpected is a refusal with a fixed
    /// reason text, so a peer cannot choose what the receiver writes.
    /// </para>
    /// </summary>
    internal static class NativeDropTransformPolicy
    {
        internal const string RefusedNoItem =
            "the drop item is empty, so the native drop would create nothing";
        internal const string RefusedTechPoint =
            "technology-point drops are personal rewards, not world drops";
        internal const string RefusedWorker =
            "worker-bound drops are refused until worker custody exists";
        internal const string RefusedNoDefinition =
            "the drop item has no definition, so the native drop cannot be predicted";
        internal const string RefusedNoPlayer =
            "no local player object exists, and the native drop reads it for every item";
        internal const string RefusedNoReplacementDefinition =
            "the replacement item the native drop would make has no definition";
        internal const string RefusedDestroy =
            "the native drop would destroy this item instead of dropping it";
        internal const string RefusedScript =
            "the native drop would run a script on this item";
        internal const string RefusedSplit =
            "the native drop would split this stack into several drops that cannot be verified as one";
        internal const string RefusedUnreadable =
            "the native drop of this item could not be predicted safely";

        /// <summary>
        /// True when <c>DropResGameObject.Drop(..., force_stacked_drop: true)</c>
        /// creates exactly one drop of <paramref name="item"/>'s value, of
        /// <paramref name="landedId"/>: the item's own id, or the replacement id
        /// when the native call will replace it on this machine. False, with a
        /// fixed reason in <paramref name="refusal"/>, when the call would
        /// destroy the item, run a script on it, swap a worker for it, split it
        /// into several drops, or cannot be predicted.
        /// </summary>
        internal static bool TryPredictPlainDrop(
            Item item, out string landedId, out string refusal)
        {
            landedId = string.Empty;
            refusal = RefusedUnreadable;
            try
            {
                if (item == null || item.IsEmpty())
                {
                    refusal = RefusedNoItem;
                    return false;
                }
                if (item.is_tech_point)
                {
                    refusal = RefusedTechPoint;
                    return false;
                }
                if (item.worker_unique_id > 0L)
                {
                    // The native call swaps a worker item for the worker's own
                    // on-ground item. That path has its own proof (worker
                    // custody); a plain drop never takes it.
                    refusal = RefusedWorker;
                    return false;
                }
                ItemDefinition definition = item.definition;
                if (definition == null)
                {
                    refusal = RefusedNoDefinition;
                    return false;
                }
                // The native call dereferences the player for every item that
                // has a definition (it reads the replacement flag from it).
                MainGame game = MainGame.me;
                WorldGameObject player = game == null ? null : game.player;
                if (player == null)
                {
                    refusal = RefusedNoPlayer;
                    return false;
                }

                string landed = item.id;
                ItemDefinition landedDefinition = definition;
                var replace = definition.item_replace;
                if (replace != null &&
                    !string.IsNullOrEmpty(replace.replace_id) &&
                    !string.IsNullOrEmpty(replace.player_flag) &&
                    player.GetParamInt(replace.player_flag) > 0)
                {
                    // The replacement is built from the id and the value only:
                    // it has no worker, no nested items and no parameters.
                    landed = replace.replace_id;
                    GameBalance balance = GameBalance.me;
                    landedDefinition = balance == null
                        ? null
                        : balance.GetDataOrNull<ItemDefinition>(landed);
                    if (landedDefinition == null)
                    {
                        refusal = RefusedNoReplacementDefinition;
                        return false;
                    }
                }

                // The script and destroy flags and the stack size are read from
                // the item the native call ends up with.
                if (!string.IsNullOrEmpty(landedDefinition.run_script_after_drop))
                {
                    refusal = RefusedScript;
                    return false;
                }
                if (landedDefinition.destroy_after_drop)
                {
                    refusal = RefusedDestroy;
                    return false;
                }
                // With force_stacked_drop a value above one is dropped as one
                // stack of up to stack_count; a larger value becomes several
                // drops and the call returns only the last. A stack size of zero
                // means the call does not cap the value.
                int stack = landedDefinition.stack_count;
                if (item.value > 1 && stack > 0 && item.value > stack)
                {
                    refusal = RefusedSplit;
                    return false;
                }

                landedId = landed;
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                landedId = string.Empty;
                refusal = RefusedUnreadable;
                return false;
            }
        }
    }
}
