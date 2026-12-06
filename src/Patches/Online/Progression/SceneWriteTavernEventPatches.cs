using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The guest's captures and the host's announces of the three tavern event kinds (decision 113, notes FW to FY).
    /// Flow_DestroyWGOsListIfNotNull: a guest's list of event visitors goes to the host first; the native destroys of those
    /// objects are held while the list is taken (<see cref="DestroyListHolds"/>), and the host's destroy reaches the guest.
    /// Flow_TavernEngineRemoveVisitors: the guest runs the node natively and sends the write, so the host applies it once.
    /// Flow_TavernEventSpawnVisitors: a guest's body is held and the host runs it; the host's announce carries the spawned
    /// objects and their flags. The host's own native runs of the visitor move and the spawn announce through the postfixes below.
    /// </summary>
    internal static class SceneWriteTavernEventPatches
    {
        private static readonly HashSet<long> destroyListHeld = new HashSet<long>();

        /// <summary>True while a guest's Flow_DestroyWGOsListIfNotNull list is taken: the body's destroy of this object is held.</summary>
        internal static bool DestroyListHolds(WorldGameObject target)
        {
            return target != null && destroyListHeld.Contains(target.unique_id);
        }

        /// <summary>Flow_DestroyWGOsListIfNotNull, before its body: the reviewed event visitors of the list go to the host as one list.</summary>
        internal static void DestroyListBegin()
        {
            destroyListHeld.Clear();
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.DestroyWGOsListKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, "WGOs List", out List<WorldGameObject> list) || list == null)
                    return;
                var ids = new List<long>();
                foreach (WorldGameObject wgo in list)
                {
                    if (wgo != null && SceneWriteFamilyPatches.IsSharedObject(wgo) && IsEventVisitorTag(wgo.custom_tag) &&
                        !ids.Contains(wgo.unique_id))
                        ids.Add(wgo.unique_id);
                }

                if (ids.Count == 0)
                    return;
                SceneWriteSendOutcome outcome = SceneWriteGuestLive.WriteTargets(SceneWriteFamilyAppliers.DestroyWGOsListKind, ids.ToArray(),
                    new SceneWriteLiteral[0], null);
                if (outcome == SceneWriteSendOutcome.Sent || outcome == SceneWriteSendOutcome.Queued)
                    destroyListHeld.UnionWith(ids);
            }
            catch (Exception)
            {
                destroyListHeld.Clear();
            }
        }

        /// <summary>Flow_DestroyWGOsListIfNotNull, after its body: the hold ends with the node's firing.</summary>
        internal static void DestroyListEnd()
        {
            destroyListHeld.Clear();
        }

        private static bool IsEventVisitorTag(string tag)
        {
            if (tag == null)
                return false;
            foreach (string reviewed in SceneWriteFamilyAppliers.EventVisitorTags)
            {
                if (string.Equals(tag, reviewed, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Flow_TavernEventSpawnVisitors, before its body on a guest's running node: the body is held and the host runs it. The hold
        /// starts only when the scene lane takes the write; then the node's own flow output is called here, and the body is skipped.
        /// Returns false when the body is held, true when it runs as before.
        /// </summary>
        internal static bool SpawnBodyTakes(object instance, Flow f)
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.TavernSpawnVisitorsKind || frame.Node == null || !SceneWriteLive.IsGuestRun() ||
                !SceneWriteGuestLive.CoversCurrentNode())
                return true;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.TavernEventName, out string name) ||
                !SceneWriteFamilyAppliers.IsEventNameShape(name))
                return true;
            FlowOutput flowOut = instance == null ? null : AccessTools.Field(instance.GetType(), "flow_out")?.GetValue(instance) as FlowOutput;
            if (flowOut == null)
                return true;
            SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.TavernSpawnVisitorsKind, 0L,
                new SceneWriteLiteral[0]);
            if (outcome != SceneWriteSendOutcome.Sent && outcome != SceneWriteSendOutcome.Queued)
                return true;
            flowOut.Call(f);
            return false;
        }

        /// <summary>
        /// The host's own native spawn (the node ran on the host, not through the applier): the spawned visitors and viewers, and their
        /// flags, go to every member. The node's lists are read from the node the frame names.
        /// </summary>
        internal static void SpawnAnnounceNative()
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.TavernSpawnVisitorsKind || frame.Node == null || SceneWriteLive.IsGuestRun())
                return;
            var entries = new List<TavernEventNoticeWire.Entry>();
            AddEntries(frame.Node, "visitors", TavernEventNoticeWire.IsInEventFlag, entries);
            AddEntries(frame.Node, "viewers", TavernEventNoticeWire.IsInEventFlag | TavernEventNoticeWire.IsCustomAnimFlag, entries);
            if (entries.Count > 0 && entries.Count <= TavernEventNoticeWire.MaximumEntries)
                TavernEventNoticeHost.AnnounceNative(TavernEventNoticeWire.SpawnOperation, entries);
        }

        private static void AddEntries(object node, string field, byte flags, List<TavernEventNoticeWire.Entry> entries)
        {
            FieldInfo info = AccessTools.Field(node.GetType(), field);
            if (info == null || !(info.GetValue(node) is List<WorldGameObject> list))
                return;
            foreach (WorldGameObject wgo in list)
            {
                if (wgo != null && wgo.unique_id > 0L)
                    entries.Add(new TavernEventNoticeWire.Entry(wgo.unique_id, flags));
            }
        }
    }

    /// <summary>Flow_DestroyWGOsListIfNotNull's RegisterPorts callback: the list capture before the body and the hold's end after it.</summary>
    [HarmonyPatch]
    internal static class SceneWriteTavernDestroyListCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_DestroyWGOsListIfNotNull));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static void Prefix()
        {
            SceneWriteTavernEventPatches.DestroyListBegin();
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            SceneWriteTavernEventPatches.DestroyListEnd();
        }
    }

    /// <summary>
    /// Flow_TavernEngineRemoveVisitors' RegisterPorts callback: a guest's running node sends its write before the native body, which
    /// still runs on the guest's copy. The host applies the move once and notifies the other members.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneWriteTavernRemoveVisitorsCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_TavernEngineRemoveVisitors));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static void Prefix()
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.TavernRemoveVisitorsKind || frame.Node == null || !SceneWriteLive.IsGuestRun() ||
                    !SceneWriteGuestLive.CoversCurrentNode())
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.TavernRemoveVisitorsKind, 0L, new SceneWriteLiteral[0]);
            }
            catch (Exception)
            {
                // A capture that fails sends nothing; the native body runs as before.
            }
        }
    }

    /// <summary>Flow_TavernEventSpawnVisitors' RegisterPorts callback: a guest's body is held; the host's own run is announced after it.</summary>
    [HarmonyPatch]
    internal static class SceneWriteTavernSpawnVisitorsCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_TavernEventSpawnVisitors));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static bool Prefix(object __instance, Flow f)
        {
            return SceneWriteTavernEventPatches.SpawnBodyTakes(__instance, f);
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            SceneWriteTavernEventPatches.SpawnAnnounceNative();
        }
    }

    /// <summary>The host's own visitor move (the node ran on the host): the postfix announces it, unless an applier runs the call.</summary>
    [HarmonyPatch]
    internal static class TavernVisitorMoveNoticePatches
    {
        [HarmonyPatch(typeof(PlayersTavernEngine), "TemporarilyRemoveVisitors")]
        [HarmonyPostfix]
        internal static void Remove_Postfix()
        {
            TavernEventNoticeHost.AnnounceNative(TavernEventNoticeWire.RemoveOperation, null);
        }

        [HarmonyPatch(typeof(PlayersTavernEngine), "PlaceVisitorsBackAfterEvent")]
        [HarmonyPostfix]
        internal static void PlaceBack_Postfix()
        {
            TavernEventNoticeHost.AnnounceNative(TavernEventNoticeWire.PlaceBackOperation, null);
        }
    }

    /// <summary>A world object was added: the held visitor flags are retried, so a flag waits for its object only as long as needed.</summary>
    [HarmonyPatch]
    internal static class TavernEventNoticeDrainPatches
    {
        [HarmonyPatch(typeof(WorldMap), "OnAddNewWGO")]
        [HarmonyPostfix]
        internal static void OnAddNewWGO_Postfix()
        {
            TavernEventNoticeReceiver.Drain();
        }
    }
}
