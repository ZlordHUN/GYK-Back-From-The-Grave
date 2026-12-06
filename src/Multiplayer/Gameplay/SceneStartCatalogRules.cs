using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The catalog rules the host applies to a scene.start:v1 request (decisions 89-92). Each rule takes plain values
    /// that the product reads from the story catalog and the host's quest ledger, so the rules stay portable.
    /// </summary>
    internal static class SceneStartCatalogRules
    {
        /// <summary>
        /// Whether a name-started request is a named-route start of this scene. It is when one of the scene's trigger
        /// values is the started name, either as written or with the "g:" prefix that the craft end and the defeat
        /// use, and the catalog marks that trigger named (its route is "named"). A graph event (a value with a colon
        /// and no "g:") never matches a name here. Every other trigger answers WrongTrigger.
        /// </summary>
        public static bool NamedStartAccepted(string startedName, string[] triggerScripts, string[] triggerRoutes)
        {
            if (string.IsNullOrEmpty(startedName) || triggerScripts == null || triggerRoutes == null ||
                triggerRoutes.Length != triggerScripts.Length)
                return false;
            for (int i = 0; i < triggerScripts.Length; i++)
            {
                string trigger = triggerScripts[i];
                if (string.IsNullOrEmpty(trigger) || !string.Equals(triggerRoutes[i], "named", StringComparison.Ordinal))
                    continue;
                // A graph event (a colon with no "g:" prefix) is never a named route, even when the name equals it.
                string value = trigger.StartsWith("g:", StringComparison.Ordinal) ? trigger.Substring(2) : trigger;
                if (value.IndexOf(':') >= 0)
                    continue;
                if (string.Equals(trigger, startedName, StringComparison.Ordinal) ||
                    string.Equals(value, startedName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when the name is an open trigger of the scene that an open copy announces under its own name: a plain value
        /// (no colon), given the route open (note GC, decision 93). A graph event (a colon) never announces, so it is refused.
        /// </summary>
        public static bool OpenStartAccepted(string startedName, string[] triggerScripts, string[] triggerRoutes)
        {
            if (string.IsNullOrEmpty(startedName) || startedName.IndexOf(':') >= 0 || triggerScripts == null ||
                triggerRoutes == null || triggerRoutes.Length != triggerScripts.Length)
                return false;
            for (int i = 0; i < triggerScripts.Length; i++)
            {
                if (string.Equals(triggerScripts[i], startedName, StringComparison.Ordinal) &&
                    string.Equals(triggerRoutes[i], "open", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when a FireEvent start (an attached graph's event, named "graph:event") is the open trigger of a mixed scene
        /// (note GC, decision 93). The name must be one of the scene's trigger values with route open, exactly as written.
        /// The scene must be mixed: its copy key is a cutscene id, not the name itself. A bare name, a named trigger, another
        /// event and a scene that is not mixed are refused. <see cref="OpenStartAccepted"/> keeps refusing colon names for the
        /// attached-graph start path.
        /// </summary>
        public static bool FireEventOpenStartAccepted(string eventName, string copyKey, string[] triggerScripts,
            string[] triggerRoutes)
        {
            if (string.IsNullOrEmpty(eventName) || eventName.IndexOf(':') <= 0 || string.IsNullOrEmpty(copyKey) ||
                string.Equals(copyKey, eventName, StringComparison.Ordinal) || triggerScripts == null ||
                triggerRoutes == null || triggerRoutes.Length != triggerScripts.Length)
                return false;
            for (int i = 0; i < triggerScripts.Length; i++)
            {
                if (string.Equals(triggerScripts[i], eventName, StringComparison.Ordinal) &&
                    string.Equals(triggerRoutes[i], "open", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The start kind the host reads for one catalog scene (decisions 92 and 93, d-cov3c). A named route is
        /// <see cref="SceneStartWire.NamedKind"/>. A scene whose every trigger is an open route is
        /// <see cref="SceneStartWire.OpenKind"/>. Any other scene (a mixed one, or one with an unknown route) is 0, so a
        /// request for it is answered WrongTrigger and no write token is minted.
        /// </summary>
        public static byte StartKind(bool namedStartAccepted, bool everyTriggerOpen)
        {
            if (namedStartAccepted)
                return SceneStartWire.NamedKind;
            return everyTriggerOpen ? SceneStartWire.OpenKind : (byte)0;
        }

        /// <summary>
        /// The personal-grant prerequisites: every listed quest has succeeded on the host. When the catalog gives no
        /// prerequisite for the scene, the check passes.
        /// </summary>
        public static bool PreconditionsHold(string[] prerequisiteQuestIds, Func<string, bool> questSucceeded)
        {
            if (prerequisiteQuestIds == null || prerequisiteQuestIds.Length == 0)
                return true;
            if (questSucceeded == null)
                return false;
            foreach (string quest in prerequisiteQuestIds)
            {
                if (string.IsNullOrEmpty(quest) || !questSucceeded(quest))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// The one-shot record: the scene is done when one of its linked quests is a one-time quest in the catalog and
        /// has succeeded on the host. A scene with no one-time linked quest is never done by this rule.
        /// </summary>
        public static bool AlreadyDone(string[] linkedQuestIds, Func<string, bool> isOneTimeQuest,
            Func<string, bool> questSucceeded)
        {
            if (linkedQuestIds == null || isOneTimeQuest == null || questSucceeded == null)
                return false;
            foreach (string quest in linkedQuestIds)
            {
                if (!string.IsNullOrEmpty(quest) && isOneTimeQuest(quest) && questSucceeded(quest))
                    return true;
            }

            return false;
        }

    }

    /// <summary>
    /// The three object event starts (decision 106, note ET). Each object starts its named graph natively when it
    /// reaches zero health (its script_after_hp_0 is "g:" plus the graph). A guest's start names only the scene, so the
    /// host admits the named start of such a scene only for the member the host granted that object's death.
    /// </summary>
    internal static class SceneStartObjectEvents
    {
        /// <summary>The objects whose zero-health start may be admitted through a named route.</summary>
        public static readonly string[] Objects =
        {
            "tavern_broken_bottles",
            "warehouse_broken_barrels",
            "toilet_door_broken_for_fix",
        };

        /// <summary>Reads the member the host granted one object state's death to; false when none is held.</summary>
        public delegate bool GrantWinnerReader(long uniqueId, string objId, out ulong winner);

        public static bool IsEventObject(string objId)
        {
            return !string.IsNullOrEmpty(objId) && Array.IndexOf(Objects, objId) >= 0;
        }

        /// <summary>
        /// Whether the scene is an object event start: one of its triggers is "object:g:name" for an event object,
        /// and name is the started graph.
        /// </summary>
        public static bool IsEventScene(string startedName, string[] triggerScripts)
        {
            if (string.IsNullOrEmpty(startedName) || triggerScripts == null)
                return false;
            foreach (string trigger in triggerScripts)
            {
                if (TryReadEventTrigger(trigger, out string objId, out string target) &&
                    IsEventObject(objId) && string.Equals(target, startedName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Admits a named start of an object event scene. It needs the event object named in the request (one of the
        /// three objects), the scene's trigger "object:g:started name" for that object (the target matches the
        /// object's definition), and a grant of that object's death to the requester. Any other request is refused.
        /// </summary>
        public static bool Admits(string startedName, string[] triggerScripts, ulong requester, long eventUniqueId,
            string eventObjId, GrantWinnerReader grantWinnerOf)
        {
            if (!IsEventScene(startedName, triggerScripts) || requester == 0UL || eventUniqueId <= 0L ||
                !IsEventObject(eventObjId) || grantWinnerOf == null)
                return false;
            if (Array.IndexOf(triggerScripts, eventObjId + ":g:" + startedName) < 0)
                return false;
            return grantWinnerOf(eventUniqueId, eventObjId, out ulong winner) && winner == requester;
        }

        private static bool TryReadEventTrigger(string trigger, out string objId, out string target)
        {
            objId = null;
            target = null;
            const string marker = ":g:";
            if (string.IsNullOrEmpty(trigger))
                return false;
            int at = trigger.IndexOf(marker, StringComparison.Ordinal);
            if (at <= 0 || at + marker.Length >= trigger.Length)
                return false;
            objId = trigger.Substring(0, at);
            target = trigger.Substring(at + marker.Length);
            return target.IndexOf(':') < 0;
        }
    }

}
