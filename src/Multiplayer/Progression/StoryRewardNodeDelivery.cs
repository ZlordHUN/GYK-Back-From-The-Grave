using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What kind of host runs a pinned graph.</summary>
    internal enum StoryRewardHostKind : byte
    {
        None = 0,

        /// <summary>The graph is an object's attached script ("WGO Scripts/" plus the object definition's attached_script).</summary>
        AttachedScript = 1,

        /// <summary>The graph runs as a named flow script.</summary>
        FlowScript = 2
    }

    /// <summary>The native object occurrence a reward node is allowed to represent.</summary>
    internal enum StoryRewardTargetKind : byte
    {
        /// <summary>The attached graph's exact host object (the node's native self target).</summary>
        HostObject = 0,

        /// <summary>The current ghost returned by the pinned Flow_Talk relay path.</summary>
        GhostSpeaker = 1
    }

    /// <summary>
    /// One pinned native story reward node: a Flow_DropItem that drops a reward at an NPC. The table is the production
    /// copy of the ten Flow_DropItem rows of scripts/story-grant-node-sources.json (the two buried Flow_AddItemToWGO
    /// rows are not here and stay buried). A row that is not <see cref="Enabled"/> is known and never matches.
    /// </summary>
    internal sealed class StoryRewardNodeRow
    {
        internal const string DropNodeType = "FlowCanvas.Nodes.Flow_DropItem";
        internal const string AttachedPrefix = "WGO Scripts/";

        internal StoryRewardNodeRow(
            string resourcePath, string graphName, float x, float y, string itemId, int amount,
            string direction, string receiptId, bool enabled, bool targetWired,
            StoryRewardItemSource itemSource, StoryRewardTargetKind targetKind = StoryRewardTargetKind.HostObject)
        {
            ResourcePath = resourcePath;
            GraphName = graphName;
            X = x;
            Y = y;
            ItemId = itemId;
            Amount = amount;
            Direction = direction;
            ReceiptId = receiptId;
            Enabled = enabled;
            TargetWired = targetWired;
            ItemSource = itemSource;
            TargetKind = targetKind;
            if (resourcePath.StartsWith(AttachedPrefix, StringComparison.Ordinal))
            {
                HostKind = StoryRewardHostKind.AttachedScript;
                HostName = resourcePath.Substring(AttachedPrefix.Length);
            }
            else
            {
                HostKind = StoryRewardHostKind.FlowScript;
                HostName = resourcePath;
            }
        }

        /// <summary>The production graph resource path, as the pin names it.</summary>
        internal string ResourcePath { get; }

        /// <summary>The graph's name (the last part of the resource path).</summary>
        internal string GraphName { get; }

        internal StoryRewardHostKind HostKind { get; }

        /// <summary>The attached_script of the host object, or the flow script name.</summary>
        internal string HostName { get; }

        /// <summary>The node's editor position. Two graphs of one name differ here.</summary>
        internal float X { get; }

        internal float Y { get; }

        /// <summary>The item the node drops, exactly as Flow_DropItem computes it.</summary>
        internal string ItemId { get; }

        internal int Amount { get; }

        /// <summary>The node's Direction port value (an enum name).</summary>
        internal string Direction { get; }

        /// <summary>The catalogued personal grant receipt; Gerry's shovel aliases it only after possession is observed.</summary>
        internal string ReceiptId { get; }

        /// <summary>False for a known row that a later slice enables.</summary>
        internal bool Enabled { get; }

        /// <summary>The "WGO to drop" port is wired (only the ghost's relay). Every other row drops at its own object.</summary>
        internal bool TargetWired { get; }

        /// <summary>The native target occurrence that must be proven before this row can match.</summary>
        internal StoryRewardTargetKind TargetKind { get; }

        /// <summary>Null when the Item port is not wired; the pure Flow_CreateItem that feeds it otherwise.</summary>
        internal StoryRewardItemSource ItemSource { get; }

        internal bool ItemWired => ItemSource != null;
    }

    /// <summary>The pure Flow_CreateItem node that feeds a pinned drop node's Item port.</summary>
    internal sealed class StoryRewardItemSource
    {
        internal StoryRewardItemSource(float x, float y, string itemId, int count)
        {
            X = x;
            Y = y;
            ItemId = itemId;
            Count = count;
        }

        internal float X { get; }
        internal float Y { get; }
        internal string ItemId { get; }
        internal int Count { get; }
    }

    /// <summary>
    /// What the running node and its graph show, read before anything is decided. Port values are the node's own
    /// effective ones (the item and amount Flow_DropItem would drop), not the literals stored in the asset.
    /// </summary>
    internal struct StoryRewardNodeFacts
    {
        internal string NodeType;
        internal string GraphName;
        internal StoryRewardHostKind HostKind;
        internal string HostName;
        internal float X;
        internal float Y;
        internal bool TargetWired;
        internal StoryRewardTargetKind TargetKind;
        internal bool TargetIsCurrentOccurrence;
        internal bool ResourceWired;
        internal bool ItemWired;
        internal bool AmountWired;
        internal bool DirectionWired;
        internal string Direction;
        internal string ItemId;
        internal int Amount;

        /// <summary>Set only when the Item port is wired: the source node must be a Flow_CreateItem.</summary>
        internal bool SourceIsCreateItem;
        internal float SourceX;
        internal float SourceY;
        internal bool SourceItemIdWired;
        internal bool SourceCountWired;
        internal string SourceItemId;
        internal int SourceCount;
    }

    /// <summary>The answer a bag gives for one delivery attempt.</summary>
    internal enum StoryRewardPlacement : byte
    {
        /// <summary>The bag took the whole item.</summary>
        Placed = 0,

        /// <summary>The bag took none of it.</summary>
        NotPlaced = 1,

        /// <summary>The bag took some of it, or the result is unknown.</summary>
        Unclear = 2
    }

    /// <summary>How one admitted node run ended.</summary>
    internal enum StoryRewardOutcome : byte
    {
        /// <summary>Nothing was confirmed. The native node runs and calls its own Out.</summary>
        FellBackToNative = 0,

        /// <summary>The bag took the item. Out was called once.</summary>
        Delivered = 1,

        /// <summary>The bag could not take all of it and the rest was dropped at the player's feet. Out was called once.</summary>
        DroppedAtFeet = 2,

        /// <summary>
        /// The world, session, actor or graph changed before delivery was confirmed. Nothing further was written and the
        /// native callback must not run in a different or stopped world.
        /// </summary>
        Abandoned = 3,

        /// <summary>An existing shovel receipt proves that this node's reward was already delivered.</summary>
        AlreadyDelivered = 4,

        /// <summary>An observed shovel was adopted under the existing shared shovel receipt policy.</summary>
        AdoptedExistingItem = 5
    }

    /// <summary>Receipt handling for a reward whose native route has another per-character producer.</summary>
    internal enum StoryRewardReceiptDisposition : byte
    {
        /// <summary>No receipt policy applies, or the item is still owed and can be delivered.</summary>
        Deliver = 0,

        /// <summary>A durable receipt already proves delivery, so this node only continues.</summary>
        AlreadyDelivered = 1,

        /// <summary>An existing item was observed and adopted under the existing receipt policy.</summary>
        AdoptedExistingItem = 2,

        /// <summary>The current actor or owned data could not be read, so the caller must keep the native callback.</summary>
        Refused = 3
    }

    /// <summary>
    /// Durable identity for the local trigger that began an asynchronous native graph. The same session, world, actor,
    /// save and personal roots must still own the resumed reward callback.
    /// </summary>
    internal sealed class StoryRewardActorBinding
    {
        internal StoryRewardActorBinding(
            object game, object session, object world, object graph, object actor, object save,
            object characterData, object parameters, object actorHandle, ulong sessionGeneration,
            bool authenticatedLocalActor, bool onlineCoopEnabled)
        {
            Game = game;
            Session = session;
            World = world;
            Graph = graph;
            Actor = actor;
            Save = save;
            CharacterData = characterData;
            Parameters = parameters;
            ActorHandle = actorHandle;
            SessionGeneration = sessionGeneration;
            AuthenticatedLocalActor = authenticatedLocalActor;
            OnlineCoopEnabled = onlineCoopEnabled;
        }

        internal object Game { get; }
        internal object Session { get; }
        internal object World { get; }
        internal object Graph { get; }
        internal object Actor { get; }
        internal object Save { get; }
        internal object CharacterData { get; }
        internal object Parameters { get; }
        internal object ActorHandle { get; }
        internal ulong SessionGeneration { get; }
        internal bool AuthenticatedLocalActor { get; }
        internal bool OnlineCoopEnabled { get; }

        internal bool Matches(StoryRewardActorBinding current)
            => current != null && AuthenticatedLocalActor && OnlineCoopEnabled &&
                current.AuthenticatedLocalActor && current.OnlineCoopEnabled &&
                SessionGeneration == current.SessionGeneration &&
                ReferenceEquals(Game, current.Game) && ReferenceEquals(Session, current.Session) &&
                ReferenceEquals(World, current.World) && ReferenceEquals(Graph, current.Graph) &&
                ReferenceEquals(Actor, current.Actor) &&
                ReferenceEquals(Save, current.Save) && ReferenceEquals(CharacterData, current.CharacterData) &&
                ReferenceEquals(Parameters, current.Parameters) && ReferenceEquals(ActorHandle, current.ActorHandle);
    }

    /// <summary>The local actor's standing for one run, as the live personal-mutation fence resolves it.</summary>
    internal enum StoryRewardActor : byte
    {
        /// <summary>An offline game or a pre-spawn character: the native node runs.</summary>
        Offline = 0,

        /// <summary>The authenticated live local player: this run may deliver.</summary>
        Admitted = 1,

        /// <summary>Any other actor or a refused admission (a host run for a remote member, a replaced actor).</summary>
        Refused = 2
    }

    /// <summary>
    /// The local player's bag and the node's own continuation, as the delivery sees them. The live implementation reads the
    /// game; a test supplies a double. Every member that can run game callbacks may throw.
    /// </summary>
    internal interface IStoryRewardBag
    {
        /// <summary>
        /// The session, the local actor, the save and the character's data root are still exactly the ones this run was
        /// admitted on. Callback-free.
        /// </summary>
        bool IsCurrent();

        /// <summary>The exact captured world, session, actor and graph are still current, ignoring personal data roots.</summary>
        bool IsSameWorld();

        /// <summary>The node's graph still runs on the object it started on.</summary>
        bool IsGraphCurrent();

        /// <summary>The number of this item in the bag (bags included). False when it cannot be read.</summary>
        bool TryCount(string itemId, out int count);

        /// <summary>The native add. Its result is what the game reports; it may also have changed the bag when it throws.</summary>
        bool Add(string itemId, int amount);

        /// <summary>The pickup popup and tool equip a native pickup shows after a full add.</summary>
        void Present(string itemId, int amount);

        /// <summary>Drops the item at the local player's feet. True when the drop was made.</summary>
        bool DropAtFeet(string itemId, int amount);

        /// <summary>
        /// Checks an existing character receipt before delivery. For the Gerry shovel this may record the shared
        /// receipt only after an existing shovel is observed; other rewards return <see cref="StoryRewardReceiptDisposition.Deliver"/>.
        /// </summary>
        StoryRewardReceiptDisposition PrepareReceipt(string itemId);

        /// <summary>Records the Gerry shovel aliases only after the item is observed in the admitted character bag.</summary>
        bool RecordReceiptAfterPossession(string itemId);

        /// <summary>Calls the node's Out port.</summary>
        void Continue();
    }

    /// <summary>
    /// Story rewards go straight into the triggering player's bag (decision A7). Each node run is its occurrence. The
    /// Gerry shovel also consults its existing two-receipt alias policy to suppress a second personal copy; other rows do
    /// not read or write receipts, and the native ground copy is skipped only after this run's bag add or feet drop is confirmed.
    /// </summary>
    internal static class StoryRewardNodeDelivery
    {
        private static readonly StoryRewardNodeRow[] Table =
        {
            // The three blacksmith nodes. The old blacksmith graph shares the graph name and has none of these positions.
            Row("WGO Scripts/npc_blacksmith", "npc_blacksmith", 8565f, 5265f, "broken_sword", 1, "ToPlayer", "gykmp_story_grant_prologue_blacksmith_broken_sword", true),
            Row("WGO Scripts/npc_blacksmith", "npc_blacksmith", 8820f, 5265f, "pot_mana", 2, "ToPlayer", "gykmp_story_grant_prologue_blacksmith_mana_potions", true),
            Row("WGO Scripts/npc_blacksmith", "npc_blacksmith", 9435f, 5265f, "whetstone", 1, "ToPlayer", "gykmp_story_grant_prologue_blacksmith_whetstone", true),
            Row("WGO Scripts/npc_bishop", "npc_bishop", 8025f, 6795f, "scroll_blue", 1, "None", "gykmp_story_grant_church_bishop_bowls_guide", true),
            Row("WGO Scripts/npc_teodoro", "npc_teodoro", 12210f, 19395f, "witchers_eye", 1, "ToPlayer", "gykmp_story_grant_game_of_crone_witchers_eye", true),
            Row("WGO Scripts/npc_witch", "npc_witch", 14805f, 22200f, "memory_potion_receipt", 1, "ToPlayer", "gykmp_story_grant_game_of_crone_memory_potion_receipt", true),
            Row("WGO Scripts/npc_witch", "npc_witch", 15675f, 21900f, "memory_powder", 3, "ToPlayer", "gykmp_story_grant_game_of_crone_memory_powder", true),
            // The three teleport scrolls come from a wired Flow_CreateItem, not from the node's own Res_id.
            Row("WGO Scripts/npc_alarich", "npc_alarich", 11685f, 13425f, "teleport_scroll", 3, "ToPlayer", "gykmp_story_grant_game_of_crone_alarich_teleport_scrolls", true,
                itemSource: new StoryRewardItemSource(11505f, 13545f, "teleport_scroll", 3)),
            // The ghost's native permission drop targets the exact Flow_Talk speaker through its serialized relay.
            Row("ghost_comes_after_players_sleep", "ghost_comes_after_players_sleep", 9855f, 5445f, "permission", 1, "ToPlayer", "gykmp_story_grant_prologue_first_exhumation_permission", true, targetWired: true, targetKind: StoryRewardTargetKind.GhostSpeaker),
            // Gerry's native shovel drop is the live talking_skull object's tutor_cemetery event occurrence.
            Row("WGO Scripts/talking_skull", "talking_skull", 7140f, 5760f, "shovel_0", 1, "ToPlayer", "gykmp_story_grant_prologue_first_cemetery_shovel", true),
        };

        private static StoryRewardNodeRow Row(
            string resourcePath, string graphName, float x, float y, string itemId, int amount,
            string direction, string receiptId, bool enabled, bool targetWired = false,
            StoryRewardItemSource itemSource = null, StoryRewardTargetKind targetKind = StoryRewardTargetKind.HostObject)
            => new StoryRewardNodeRow(resourcePath, graphName, x, y, itemId, amount, direction, receiptId, enabled,
                targetWired, itemSource, targetKind);

        /// <summary>The ten pinned Flow_DropItem rows, enabled or not.</summary>
        internal static IReadOnlyList<StoryRewardNodeRow> Rows => Table;

        /// <summary>
        /// Whether a node of this graph name at this position is one of the pinned rows. Cheap; the live patch asks it
        /// first so that every other Flow_DropItem in every graph runs natively without reading any port.
        /// </summary>
        internal static bool IsCandidate(string graphName, float x, float y)
        {
            if (string.IsNullOrEmpty(graphName)) return false;
            for (int i = 0; i < Table.Length; i++)
            {
                StoryRewardNodeRow row = Table[i];
                if (row.Enabled && row.X == x && row.Y == y &&
                    string.Equals(row.GraphName, graphName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Whether any enabled row sits at this editor position, whatever its graph. The live patch uses it only to log
        /// once when a pinned position shows up under another graph name; it never decides a delivery.
        /// </summary>
        internal static bool IsPinnedPosition(float x, float y)
        {
            for (int i = 0; i < Table.Length; i++)
                if (Table[i].Enabled && Table[i].X == x && Table[i].Y == y) return true;
            return false;
        }

        /// <summary>
        /// The one enabled row these facts describe, exactly: node type, graph, host, position, every port's wire state and
        /// effective value, and for a wired Item port the Flow_CreateItem that feeds it. Anything else (a wired Res_id or
        /// Amount that the pin calls unwired, a changed source, an unknown graph at a known position) is not a match.
        /// </summary>
        internal static bool TryMatch(StoryRewardNodeFacts facts, out StoryRewardNodeRow row)
        {
            row = null;
            if (!string.Equals(facts.NodeType, StoryRewardNodeRow.DropNodeType, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(facts.GraphName) || string.IsNullOrEmpty(facts.HostName) ||
                string.IsNullOrEmpty(facts.ItemId) || facts.Amount <= 0)
                return false;
            for (int i = 0; i < Table.Length; i++)
            {
                StoryRewardNodeRow candidate = Table[i];
                if (!candidate.Enabled || !Describes(candidate, facts)) continue;
                row = candidate;
                return true;
            }
            return false;
        }

        private static bool Describes(StoryRewardNodeRow row, StoryRewardNodeFacts facts)
        {
            if (row.X != facts.X || row.Y != facts.Y ||
                !string.Equals(row.GraphName, facts.GraphName, StringComparison.Ordinal) ||
                row.HostKind != facts.HostKind ||
                !string.Equals(row.HostName, facts.HostName, StringComparison.Ordinal) ||
                row.TargetWired != facts.TargetWired || facts.ResourceWired || facts.AmountWired ||
                facts.DirectionWired || row.TargetKind != facts.TargetKind || !facts.TargetIsCurrentOccurrence ||
                row.ItemWired != facts.ItemWired ||
                !string.Equals(row.Direction, facts.Direction, StringComparison.Ordinal) ||
                !string.Equals(row.ItemId, facts.ItemId, StringComparison.Ordinal) || row.Amount != facts.Amount)
                return false;
            StoryRewardItemSource source = row.ItemSource;
            if (source == null) return !facts.SourceIsCreateItem;
            return facts.SourceIsCreateItem && source.X == facts.SourceX && source.Y == facts.SourceY &&
                !facts.SourceItemIdWired && !facts.SourceCountWired &&
                string.Equals(source.ItemId, facts.SourceItemId, StringComparison.Ordinal) &&
                source.Count == facts.SourceCount;
        }

        /// <summary>
        /// Whether this run may deliver at all. Offline or solo-host play, a refused or replaced actor (a host run for a
        /// remote member, a different ambient character), a replayed or on-behalf run, a remote presentation and a graph
        /// that does not run all keep the native node.
        /// </summary>
        internal static bool Admit(
            StoryRewardActor actor, bool replayCaused, bool onBehalfCaused,
            bool remotePresentation, bool graphRunning, bool onlineCoopEnabled)
            => actor == StoryRewardActor.Admitted && onlineCoopEnabled && !replayCaused &&
                !onBehalfCaused && !remotePresentation && graphRunning;

        /// <summary>Whether the local character may act on one existing Gerry shovel occurrence.</summary>
        internal static bool IsGerryShovel(string itemId, string receiptId)
            => string.Equals(itemId, SharedGerryShovelGrantPolicy.ItemId, StringComparison.Ordinal) &&
                string.Equals(receiptId, SharedGerryShovelGrantPolicy.CatalogReceiptId, StringComparison.Ordinal);

        /// <summary>Classifies a pinned graph host using the attached-script name and exact object identity.</summary>
        internal static StoryRewardHostKind ClassifyHost(
            string attachedScript, bool sameObject, string scriptName, out string hostName)
        {
            if (sameObject && !string.IsNullOrEmpty(attachedScript))
            {
                hostName = attachedScript;
                return StoryRewardHostKind.AttachedScript;
            }
            if (!string.IsNullOrEmpty(scriptName))
            {
                hostName = scriptName;
                return StoryRewardHostKind.FlowScript;
            }
            hostName = string.Empty;
            return StoryRewardHostKind.None;
        }

        /// <summary>
        /// Placement of one native add, by the same rules as <see cref="DropPlacementPolicy"/>. <paramref name="toDrop"/>
        /// is what must still be dropped: nothing when placed, the remainder of a proven partial add, otherwise the whole
        /// amount (a rare duplicate, never a loss).
        /// </summary>
        internal static StoryRewardPlacement Decide(
            bool nativeResult, bool threw, bool beforeKnown, int before, bool afterKnown, int after,
            int amount, bool mayHaveSideEffects, out int toDrop)
        {
            toDrop = amount;
            bool counted = beforeKnown && afterKnown;
            DropPlacementOutcome outcome = DropPlacementPolicy.Decide(
                true, nativeResult, threw, counted ? before : 0, counted ? after : 0, amount,
                counted, mayHaveSideEffects);
            if (outcome == DropPlacementOutcome.Placed)
            {
                toDrop = 0;
                return StoryRewardPlacement.Placed;
            }
            if (outcome == DropPlacementOutcome.NotPlaced)
                return StoryRewardPlacement.NotPlaced;
            if (counted && !mayHaveSideEffects)
            {
                long delta = (long)after - before;
                if (delta > 0 && delta < amount) toDrop = amount - (int)delta;
            }
            return StoryRewardPlacement.Unclear;
        }

        /// <summary>
        /// One admitted node run: add the item to the bag, drop what the bag did not take at the player's feet, then call
        /// Out once. The caller runs the native node when this returns <see cref="StoryRewardOutcome.FellBackToNative"/>.
        /// </summary>
        internal static StoryRewardOutcome Run(IStoryRewardBag bag, string itemId, int amount, bool mayHaveSideEffects)
        {
            if (bag == null || string.IsNullOrEmpty(itemId) || amount <= 0)
                return StoryRewardOutcome.FellBackToNative;
            if (!Current(bag)) return FallbackOrAbandon(bag);

            StoryRewardReceiptDisposition receiptDisposition;
            try { receiptDisposition = bag.PrepareReceipt(itemId); }
            catch (Exception) { receiptDisposition = StoryRewardReceiptDisposition.Refused; }
            if (!Current(bag)) return FallbackOrAbandon(bag);
            if (receiptDisposition == StoryRewardReceiptDisposition.Refused)
                return FallbackOrAbandon(bag);
            if (receiptDisposition == StoryRewardReceiptDisposition.AlreadyDelivered ||
                receiptDisposition == StoryRewardReceiptDisposition.AdoptedExistingItem)
            {
                if (!GraphCurrent(bag)) return StoryRewardOutcome.Abandoned;
                bag.Continue();
                return receiptDisposition == StoryRewardReceiptDisposition.AlreadyDelivered
                    ? StoryRewardOutcome.AlreadyDelivered
                    : StoryRewardOutcome.AdoptedExistingItem;
            }

            bool beforeKnown = TryCount(bag, itemId, out int before);
            bool nativeResult = false;
            bool threw = false;
            try { nativeResult = bag.Add(itemId, amount); }
            catch (Exception) { threw = true; }

            // The add can run game callbacks (quest checks, auto-use, equipment): everything it was admitted on is
            // proven again before another write. A changed root is never written or dropped into.
            if (!Current(bag)) return FallbackOrAbandon(bag);

            bool afterKnown = TryCount(bag, itemId, out int after);
            // A count reader is expected to be passive, but no later personal write is allowed if its roots changed.
            if (!Current(bag)) return FallbackOrAbandon(bag);
            StoryRewardPlacement placement = Decide(nativeResult, threw, beforeKnown, before, afterKnown, after,
                amount, mayHaveSideEffects, out int toDrop);
            StoryRewardOutcome outcome;
            if (placement == StoryRewardPlacement.Placed)
            {
                if (!Current(bag)) return FallbackOrAbandon(bag);
                try { bag.RecordReceiptAfterPossession(itemId); }
                catch (Exception) { }
                if (!Current(bag)) return FallbackOrAbandon(bag);
                try { bag.Present(itemId, amount); }
                catch (Exception) { }
                outcome = StoryRewardOutcome.Delivered;
            }
            else
            {
                bool dropped = false;
                try { dropped = bag.DropAtFeet(itemId, toDrop); }
                catch (Exception) { }
                // An unconfirmed feet drop leaves the native copy to run: a rare duplicate, never a loss.
                if (!dropped) return FallbackOrAbandon(bag);
                outcome = StoryRewardOutcome.DroppedAtFeet;
            }

            if (GraphCurrent(bag)) bag.Continue();
            return outcome;
        }

        private static StoryRewardOutcome FallbackOrAbandon(IStoryRewardBag bag)
        {
            try
            {
                return bag != null && bag.IsSameWorld()
                    ? StoryRewardOutcome.FellBackToNative
                    : StoryRewardOutcome.Abandoned;
            }
            catch (Exception) { return StoryRewardOutcome.Abandoned; }
        }

        private static bool Current(IStoryRewardBag bag)
        {
            try { return bag.IsCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool GraphCurrent(IStoryRewardBag bag)
        {
            try { return bag.IsGraphCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool TryCount(IStoryRewardBag bag, string itemId, out int count)
        {
            count = 0;
            try { return bag.TryCount(itemId, out count) && count >= 0; }
            catch (Exception) { return false; }
        }
    }
}
