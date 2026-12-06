using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        internal static bool TryPrepareCarryVisual(string itemId, out Item projection)
        {
            projection = null;
            if (!PlayerVisualPacketCodec.IsValidCarryId(itemId)) return false;
            return itemId.Length == 0 || TryCreateRemoteOverheadProjection(itemId, out projection, out _);
        }

        /// <summary>
        /// What another player's character is shown carrying here, if anything.
        /// Read-only, for checks such as the first morgue exit; it is only the
        /// shown copy, never campaign state, and callers must not mutate it.
        /// </summary>
        internal static bool TryGetSessionActorCarriedItem(BaseCharacterComponent character, out Item carried)
        {
            carried = null;
            return character != null &&
                SessionActorOverheadProjections.TryGetValue(character, out carried) &&
                carried != null && !carried.IsEmpty();
        }

        internal static void ApplyFastCarryVisual(BaseCharacterComponent character, Item projection)
        {
            if (character == null) return;
            if (projection != null)
            {
                ApplyRemoteOverheadProjection(character, projection);
                return;
            }
            // An empty carry heartbeat must not cancel a currently equipped tool
            // or fishing/work pose. Clear only the overhead layer and raised arms.
            bool wasCarrying = SessionActorOverheadProjections.Remove(character);
            var renderer = character.player?.spr_overhead_obj;
            if (renderer != null)
            {
                renderer.gameObject.SetActive(false);
                renderer.sprite = null;
            }
            var animator = character.wgo?.components?.animator;
            if (animator != null && wasCarrying)
                animator.SetFloat("walk_type_f", character.anim_state == CharAnimState.Tool ? -0.1f : 0f);
        }

        private static bool TryCreateRemoteOverheadProjection(
            Item incoming,
            out Item projection,
            out string error)
        {
            return TryCreateRemoteOverheadProjection(incoming?.id, out projection, out error);
        }

        private static bool TryCreateRemoteOverheadProjection(
            string itemId,
            out Item projection,
            out string error)
        {
            projection = null;
            error = string.Empty;
            if (!NativeItemStateBoundary.EnsureCoverage(ItemOwnershipContext.SessionActorProjection))
            {
                error = "remote carried-item native field coverage is unavailable";
                return false;
            }
            StateOwnershipRule idRule =
                StateOwnershipPolicy.ClassifyItemField(
                    ItemOwnershipContext.SessionActorProjection,
                    "id");
            StateOwnershipRule valueRule =
                StateOwnershipPolicy.ClassifyItemField(
                    ItemOwnershipContext.SessionActorProjection,
                    "value");
            if (idRule.Ownership != StateOwnershipKind.SessionRuntime ||
                valueRule.Ownership != StateOwnershipKind.SessionRuntime)
            {
                error = "remote carried-item projection policy is unavailable";
                return false;
            }

            if (string.IsNullOrWhiteSpace(itemId) ||
                itemId.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                !string.Equals(
                    itemId,
                    itemId.Trim(),
                    System.StringComparison.Ordinal))
            {
                error = "item id is missing or exceeds its bound";
                return false;
            }

            for (int i = 0; i < itemId.Length; i++)
            {
                if (char.IsControl(itemId[i]))
                {
                    error = "item id contains a control character";
                    return false;
                }
            }

            try
            {
                ItemDefinition definition =
                    GameBalance.me?.GetDataOrNull<ItemDefinition>(itemId);
                if (definition == null)
                {
                    error = "item id is not present in the installed balance";
                    return false;
                }
                if (definition.autouse)
                {
                    error = "auto-use items are not valid remote carried visuals";
                    return false;
                }

                // Only the installed definition id is required to render a remote
                // carried item. Do not retain peer-supplied params, worker links,
                // nested inventories, expressions, counts, or serialization state.
                projection = new Item(itemId, 1);
                if (projection.definition == null)
                {
                    projection = null;
                    error = "item projection could not resolve its definition";
                    return false;
                }
                return true;
            }
            catch
            {
                projection = null;
                error = "item projection could not be built safely";
                return false;
            }
        }

        private static void ApplyRemoteOverheadProjection(
            BaseCharacterComponent character,
            Item projection)
        {
            if (character == null)
                return;

            // BaseCharacterComponent.SetOverheadItem is intentionally not used for
            // a remote actor: vanilla also checks local campaign quests and may
            // auto-use the Item against MainGame.me.player. The projection is kept
            // outside vanilla's logical overhead_item field so drop, insert, worker,
            // and script APIs cannot materialize this visual copy as campaign state.
            if (projection == null || projection.IsEmpty())
                SessionActorOverheadProjections.Remove(character);
            else
                SessionActorOverheadProjections[character] = projection;

            PlayerComponent player = character.player;
            if (player?.spr_overhead_obj == null)
                return;

            if (player.spr_tool != null)
                player.spr_tool.sprite = null;
            if (player.spr_tool_2 != null)
                player.spr_tool_2.sprite = null;

            bool visible = projection != null && projection.IsNotEmpty();
            player.spr_overhead_obj.gameObject.SetActive(visible);
            player.spr_overhead_obj.sprite = visible
                ? EasySpritesCollection.GetSprite(
                    projection.GetOverheadIcon(),
                    false,
                    string.Empty)
                : null;
            character.wgo?.components?.animator?.SetFloat(
                "walk_type_f",
                visible ? 0.1f : 0f);
        }
    }
}
