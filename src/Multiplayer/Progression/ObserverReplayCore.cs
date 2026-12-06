using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The class of a player-GameRes key as a replay sees it. The glue maps the ownership policy's kinds onto
    /// these values; the decision below depends on nothing else.
    /// </summary>
    internal enum ObserverParamKeyClass
    {
        Campaign,
        SessionRuntime,
        Derived,
        Personal,
        LocalConfiguration,
        ContextualSplit,
        Unclassified
    }

    /// <summary>
    /// Decisions for writes made by a story graph that an observer replays (note FD). A replay is caused when a registered
    /// replay script is running the node or is on the synchronous call stack above it. Campaign, session-runtime and derived
    /// keys pass; every other class is skipped (fail closed). Items and damage to a remote player's projection are skipped too.
    /// </summary>
    internal static class ObserverReplayPolicy
    {
        internal static bool ParamWriteSkipped(bool replayCaused, ObserverParamKeyClass keyClass)
        {
            if (!replayCaused)
                return false;
            switch (keyClass)
            {
                case ObserverParamKeyClass.Campaign:
                case ObserverParamKeyClass.SessionRuntime:
                case ObserverParamKeyClass.Derived:
                    return false;
                default:
                    return true;
            }
        }

        internal static bool ItemWriteSkipped(bool replayCaused) => replayCaused;

        // A parameter write on an Item is skipped only when that Item is the local player's own data item (the
        // WorldGameObject.data of MainGame.me.player). Every other Item, such as a door, chest or NPC, passes untouched.
        internal static bool ItemParamWriteSkipped(bool isLocalPlayerItem, bool replayCaused, ObserverParamKeyClass keyClass) =>
            isLocalPlayerItem && ParamWriteSkipped(replayCaused, keyClass);

        internal static bool DamageRefused(bool replayCaused, bool targetIsRemoteProjection) =>
            replayCaused && targetIsRemoteProjection;

        // An answer price takes a resource from the character it is charged to. While this machine applies another player's
        // dialogue choice, or while a replay it runs is on the call stack, that price must never be charged to this machine's
        // own character: the choice belongs to the other player, and a replay shows a scene without spending for the observer.
        // A price on any other target (a chest, an NPC) is not decided here.
        internal static bool PriceSkipped(bool targetIsLocalPlayer, bool applyingRemoteChoice, bool replayCaused) =>
            targetIsLocalPlayer && (applyingRemoteChoice || replayCaused);

        // A story script's item removal (the Flow_RemoveItemFromInventory node) is skipped only when it takes from the local
        // player's own data item and a replay caused it. A removal from any other object is not decided here.
        internal static bool ItemRemovalSkipped(bool isLocalPlayerItem, bool replayCaused) =>
            isLocalPlayerItem && replayCaused;

        // The whole decision for one Item.RemoveItem call, so that a suite can run it: the node on the running frame must be the
        // removal node, the container must be the local player's own data item (never null, and never matched by a missing
        // player), and the frame must be replay-caused. The replay read runs only when the first two hold. A replay read that
        // is missing or throws counts as a replay (fail closed): the skipped removal costs a duplicate at worst, never an item.
        internal static bool ItemRemovalFenced(bool topNodeIsRemovalNode, object container, object localPlayerData, Func<bool> replayCaused)
        {
            if (!topNodeIsRemovalNode)
                return false;
            if (container == null || !ReferenceEquals(container, localPlayerData))
                return false;
            bool replay;
            try
            {
                replay = replayCaused == null || replayCaused();
            }
            catch (Exception)
            {
                replay = true;
            }
            return ItemRemovalSkipped(true, replay);
        }
    }

    /// <summary>
    /// The two facts the spend fence needs, read through registered signals so that the files which compile the price guard
    /// do not reference the dialogue patches or the replay marks. The game build registers both at patch time. A signal that
    /// was never registered, or that throws, reads as true: in a co-op session the price is then skipped (fail closed), and
    /// the price is never charged to the wrong character.
    /// </summary>
    internal static class ObserverSpendSignals
    {
        private static Func<bool> applyingRemoteChoice;
        private static Func<bool> replayCaused;

        internal static void RegisterApplyingRemoteChoice(Func<bool> signal)
        {
            System.Threading.Interlocked.Exchange(ref applyingRemoteChoice, signal);
        }

        internal static void RegisterReplayCaused(Func<bool> signal)
        {
            System.Threading.Interlocked.Exchange(ref replayCaused, signal);
        }

        /// <summary>Forgets both registrations. For tests and for a clean start.</summary>
        internal static void Reset()
        {
            System.Threading.Interlocked.Exchange(ref applyingRemoteChoice, null);
            System.Threading.Interlocked.Exchange(ref replayCaused, null);
        }

        internal static bool ApplyingRemoteChoice() => ReadFailClosed(applyingRemoteChoice);

        internal static bool ReplayCaused() => ReadFailClosed(replayCaused);

        private static bool ReadFailClosed(Func<bool> signal)
        {
            if (signal == null)
                return true;
            try
            {
                return signal();
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The set of script instances registered as replays. Entries are weak: a script that is collected leaves no entry.
    /// A registration ends when its script terminates (<see cref="End"/>) or when the session clears the table.
    /// </summary>
    internal sealed class ObserverReplayRegistry<TScript> where TScript : class
    {
        private static readonly object Mark = new object();
        private readonly object sync = new object();
        private ConditionalWeakTable<TScript, object> marks = new ConditionalWeakTable<TScript, object>();

        internal void Register(TScript script)
        {
            if (script == null)
                return;
            lock (sync)
            {
                object existing;
                if (!marks.TryGetValue(script, out existing))
                    marks.Add(script, Mark);
            }
        }

        internal bool Contains(TScript script)
        {
            if (script == null)
                return false;
            lock (sync)
            {
                object existing;
                return marks.TryGetValue(script, out existing);
            }
        }

        internal void End(TScript script)
        {
            if (script == null)
                return;
            lock (sync)
            {
                marks.Remove(script);
            }
        }

        internal void Clear()
        {
            lock (sync)
            {
                marks = new ConditionalWeakTable<TScript, object>();
            }
        }
    }

    /// <summary>
    /// The nodes whose flow inputs are running, innermost last. A node pushes itself while its handler runs and pops itself
    /// when it returns, so the stack follows the synchronous call chain of the game's flow.
    /// </summary>
    internal sealed class ObserverReplayFrames<TNode> where TNode : class
    {
        private readonly List<TNode> nodes = new List<TNode>();

        internal int Depth => nodes.Count;

        internal TNode Top => nodes.Count == 0 ? null : nodes[nodes.Count - 1];

        internal void Push(TNode node)
        {
            nodes.Add(node);
        }

        internal void Pop(TNode node)
        {
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(nodes[i], node))
                {
                    nodes.RemoveRange(i, nodes.Count - i);
                    return;
                }
            }
        }

        internal bool Any(Func<TNode, bool> predicate)
        {
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (predicate(nodes[i]))
                    return true;
            }
            return false;
        }

        internal void Clear()
        {
            nodes.Clear();
        }
    }
}
