using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Tells the story-item observer which inventory changes are the story's. The inventory mutation
    /// patches already skip the mod's own applications (remote snapshots, chest moves, autopsy
    /// extraction) and the reconciliation's own writes; what remains is the game's. A reviewed quest item
    /// that entered or left the local character is the story's only when the call that did it came from a
    /// producer of the story: a script node, an expression, a craft, a pickup or the local player's own
    /// dialogue answer. A chest or bag move, a trade, a discard, a restore or a debug grant has none of
    /// those on its stack, so it is never reported as the story acquiring or consuming the item. Declining
    /// is always safe: the item then simply is not recorded, and the next real change is.
    /// <para>
    /// The stack is read as the runtime reports it; Harmony is never asked. A frame counts when the type
    /// that declares its method, or a type that encloses that one, is a listed producer in the game's
    /// assembly. On standalone Mono 6.8 with the Harmony 2.9 the game ships, the frame of a method this mod
    /// patches (the dialogue answer, the drop pickup, the crafts) is Harmony's generated wrapper, and the
    /// wrapper reports the patched method's own type, so a patched producer is matched like an unpatched
    /// one. Two things follow and are accepted, not guarded: whatever a prefix, postfix or finalizer of a
    /// patched producer does runs under that wrapper and counts as the producer's, and any other generated
    /// method that reports a producer's type (another mod's detour of a producer, a dynamic method owned by
    /// a producer type) is not told apart from the game's method. The frame behaviour was observed on
    /// standalone Mono only, not in the installed game, so it remains an installed-game check.
    /// </para>
    /// </summary>
    internal static class StoryItemObservation
    {
        // Calls that give an item: script nodes that add or create, expressions, crafts and mixed crafts,
        // pickups of drops (a script's or a craft's), the DLC camp, fishing, dungeon rooms, NPC trades.
        private static readonly HashSet<string> GivingProducers = new HashSet<string>(StringComparer.Ordinal)
        {
            "Flow_AddItemToWGO", "Flow_AddItemToWGOsList", "Flow_AddItemToItemsInventory",
            "Flow_AddObjCraftItemsToPlayer", "Flow_CreateItem", "Flow_PutItemToZoneWGOs", "Flow_DropItem",
            "Flow_DropItemAndFly", "SmartExpression", "CraftComponent", "MixedCraftGUI", "DropResGameObject",
            "WorldZone", "RefugeesCampEngine", "FishingGUI", "DungeonRoomInterior", "Trading"
        };

        // Calls that take an item: script nodes that remove or clear, expressions, crafts and mixed
        // crafts, the merchant trading node, and the local player's own click on a dialogue answer
        // (MultiAnswerOptionGUI.OnChosen). That call pays the answer's price (RemoveSmartRes) and then runs
        // the chosen script branch before it returns, so a removal that branch makes from the local
        // character is under the same frame and counts as well. An answer another player chose is applied
        // through the menu (MultiAnswerGUI.OnChosen), which is not a producer.
        private static readonly HashSet<string> TakingProducers = new HashSet<string>(StringComparer.Ordinal)
        {
            "Flow_RemoveItemFromInventory", "Flow_RemoveItemFromItemsInventory", "Flow_ClearWGOInventory",
            "Flow_ClearWGOsListInventory", "Flow_ProcessMerchantTraiding", "SmartExpression", "CraftComponent",
            "MixedCraftGUI", "MultiAnswerOptionGUI"
        };

        // How many times the stack was read. Nothing in the mod uses the number; the test suite reads it to
        // show that a change the checks before the stack read decline costs no stack read.
        private static int producerStackReadsForTest;
        internal static int ProducerStackReadsForTest => producerStackReadsForTest;

        internal static void Added(Item owner, Item item)
        {
            string id = item?.id;
            if (owner == null || !StoryQuestItemPolicy.IsRecordItem(id) || !IsObservedInventory(owner, id))
                return;
            QuestSideEffectSync.ObserveStoryItemAdded(owner, item, FindProducer(GivingProducers));
        }

        internal static void Removed(Item owner, string itemId)
        {
            if (owner == null || !StoryQuestItemPolicy.IsRecordItem(itemId) || !IsObservedInventory(owner, itemId))
                return;
            QuestSideEffectSync.ObserveStoryItemRemoved(owner, itemId, FindProducer(TakingProducers));
        }

        // The checks that need no stack come first: nothing is observed unless the observer is ready (an
        // online game that has started and can receive state, on the host and on a member alike) and the
        // inventory is in the local character's own tree. The observer applies both again after the stack
        // read, so this changes no outcome and only spares the read. It is asked as an acquisition because
        // the consumption form also asks whether the item is gone, which is the settle window's question.
        // Two checks cannot move here: the reconciliation's own writes are known only to the observer, and a
        // member needs the producer for its own report, so neither "reconciling" nor "host" spares a read.
        private static bool IsObservedInventory(Item owner, string itemId) =>
            QuestSideEffectSync.IsCurrentStoryItemEvidenceOwner(owner, itemId, StoryQuestItemTransition.Acquired);

        // Says whether a method the stack read returned is a producer of the story for this direction: its
        // declaring type, or a type enclosing it, is listed and lives in the game's assembly. A missing
        // method, a method without a declaring type or a throw declines.
        internal static bool IsVerifiedNativeProducer(MethodBase producer, StoryQuestItemTransition transition)
        {
            if (producer == null || producer.DeclaringType == null) return false;
            try
            {
                string assemblyName = producer.DeclaringType.Assembly.GetName().Name;
                if (assemblyName != "Assembly-CSharp" && assemblyName != "Assembly-CSharp-firstpass")
                    return false;
                HashSet<string> producers = transition == StoryQuestItemTransition.Acquired
                    ? GivingProducers : TakingProducers;
                for (Type type = producer.DeclaringType; type != null; type = type.DeclaringType)
                    if (producers.Contains(type.Name)) return true;
            }
            catch (Exception)
            {
            }
            return false;
        }

        // Return the actual native MethodBase, not a class name supplied by an inventory report. Assembly
        // identity is checked again when the host captures evidence, so a mod/test class with a matching
        // type name cannot impersonate a game producer. Only reached for the few reviewed quest items and
        // only after the checks above, so reading the stack is cheap enough (a tenth to a third of a
        // millisecond on standalone Mono). A throw or an unreadable frame declines.
        private static MethodBase FindProducer(HashSet<string> producers)
        {
            unchecked { producerStackReadsForTest++; }
            try
            {
                StackFrame[] frames = new StackTrace(2, false).GetFrames();
                if (frames == null) return null;
                for (int i = 0; i < frames.Length; i++)
                {
                    MethodBase method = frames[i].GetMethod();
                    for (Type type = method?.DeclaringType; type != null; type = type.DeclaringType)
                    {
                        string assemblyName = type.Assembly.GetName().Name;
                        if ((assemblyName == "Assembly-CSharp" || assemblyName == "Assembly-CSharp-firstpass") &&
                            producers.Contains(type.Name))
                            return method;
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }
    }
}
