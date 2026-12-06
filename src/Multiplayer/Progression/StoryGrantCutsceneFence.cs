using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The exact host authority and native-world identity captured before a
    /// callback-capable cutscene effect. A later append is allowed only while
    /// every identity still names the captured campaign context.
    /// </summary>
    internal sealed class StoryGrantCutsceneFence
    {
        private readonly object binding;
        private readonly object transport;
        private readonly object session;
        private readonly object game;
        private readonly object save;
        private readonly object slot;
        private readonly object worldRoot;
        private readonly ulong actor;
        private readonly ulong worldGeneration;
        private readonly Guid campaignId;

        internal StoryGrantCutsceneFence(object binding, object transport,
            object session, object game, object save, object slot,
            object worldRoot, ulong actor, ulong worldGeneration, Guid campaignId)
        {
            this.binding = binding;
            this.transport = transport;
            this.session = session;
            this.game = game;
            this.save = save;
            this.slot = slot;
            this.worldRoot = worldRoot;
            this.actor = actor;
            this.worldGeneration = worldGeneration;
            this.campaignId = campaignId;
        }

        internal ulong Actor => actor;
        internal ulong WorldGeneration => worldGeneration;
        internal Guid CampaignId => campaignId;

        internal bool Matches(StoryGrantCutsceneFence current) =>
            current != null && binding != null && transport != null && session != null &&
            game != null && save != null && slot != null && worldRoot != null &&
            actor != 0UL && worldGeneration != 0UL && campaignId != Guid.Empty &&
            ReferenceEquals(binding, current.binding) &&
            ReferenceEquals(transport, current.transport) &&
            ReferenceEquals(session, current.session) &&
            ReferenceEquals(game, current.game) &&
            ReferenceEquals(save, current.save) &&
            ReferenceEquals(slot, current.slot) &&
            ReferenceEquals(worldRoot, current.worldRoot) &&
            actor == current.actor && worldGeneration == current.worldGeneration &&
            campaignId == current.campaignId;

        /// <summary>
        /// Runs the append only for the exact captured context. Production calls
        /// this after revalidating the active host session, world and campaign.
        /// </summary>
        internal static bool RunAppendIfCurrent(StoryGrantCutsceneFence captured,
            StoryGrantCutsceneFence current, Action append)
        {
            if (captured == null || !captured.Matches(current) || append == null)
                return false;
            append();
            return true;
        }
    }

    /// <summary>
    /// Captures the original native actor target before ledger capture performs
    /// callback-capable storage reads. This fence also works when a peer has no
    /// typed campaign binding, so valid client and legacy grant paths can keep
    /// running while the target remains the same.
    /// </summary>
    internal sealed class CutscenePersonalGrantMutationFence
    {
        private readonly object game;
        private readonly object save;
        private readonly object slot;
        private readonly object worldRoot;
        private readonly object worldObjects;
        private readonly object player;
        private readonly object registeredPlayer;
        private readonly object personal;
        private readonly object inventory;
        private readonly object secondaryInventory;
        private readonly object online;
        private readonly object transport;
        private readonly object session;
        private readonly bool onlineEnabled;
        private readonly bool host;
        private readonly bool contextCurrent;
        private readonly ulong worldGeneration;
        private readonly ulong actor;

        internal CutscenePersonalGrantMutationFence(object game, object save,
            object slot, object worldRoot, object worldObjects, object player,
            object registeredPlayer, object personal, object inventory,
            object secondaryInventory, object online,
            object transport, object session, bool onlineEnabled, bool host,
            bool contextCurrent, ulong worldGeneration, ulong actor)
        {
            this.game = game;
            this.save = save;
            this.slot = slot;
            this.worldRoot = worldRoot;
            this.worldObjects = worldObjects;
            this.player = player;
            this.registeredPlayer = registeredPlayer;
            this.personal = personal;
            this.inventory = inventory;
            this.secondaryInventory = secondaryInventory;
            this.online = online;
            this.transport = transport;
            this.session = session;
            this.onlineEnabled = onlineEnabled;
            this.host = host;
            this.contextCurrent = contextCurrent;
            this.worldGeneration = worldGeneration;
            this.actor = actor;
        }

        internal bool Matches(CutscenePersonalGrantMutationFence current) =>
            current != null && ReferenceEquals(game, current.game) &&
            ReferenceEquals(save, current.save) && ReferenceEquals(slot, current.slot) &&
            ReferenceEquals(worldRoot, current.worldRoot) &&
            ReferenceEquals(worldObjects, current.worldObjects) &&
            ReferenceEquals(player, current.player) &&
            ReferenceEquals(registeredPlayer, current.registeredPlayer) &&
            ReferenceEquals(personal, current.personal) &&
            ReferenceEquals(inventory, current.inventory) &&
            ReferenceEquals(secondaryInventory, current.secondaryInventory) &&
            ReferenceEquals(online, current.online) &&
            ReferenceEquals(transport, current.transport) &&
            ReferenceEquals(session, current.session) &&
            onlineEnabled == current.onlineEnabled && host == current.host &&
            contextCurrent && current.contextCurrent &&
            worldGeneration == current.worldGeneration && actor == current.actor &&
            (session == null ? actor == 0UL : actor != 0UL);

        /// <summary>Runs a native story mutation only while its original target remains current.</summary>
        internal static bool RunIfCurrent(CutscenePersonalGrantMutationFence captured,
            CutscenePersonalGrantMutationFence current, Action mutation)
        {
            if (captured == null || !captured.Matches(current) || mutation == null)
                return false;
            mutation();
            return true;
        }
    }
}
