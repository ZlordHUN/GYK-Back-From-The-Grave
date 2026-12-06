using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Marks the native objects this machine created as mirrors of a holder's mobs (decision 97,
    // slice d-floor2b3). A mark is by object identity and lives only while the object does. The
    // co-op lanes read it to leave a mirror out of the shared mob lanes (hit intents, death claims,
    // death drops). No Unity type lives here, so the portable suites can compile it alone.
    internal static class DungeonMirrorMarks
    {
        private static readonly ConditionalWeakTable<object, object> Marked = new ConditionalWeakTable<object, object>();
        private static readonly object Marker = new object();

        internal static void Mark(object target)
        {
            if (target == null) return;
            Marked.Remove(target);
            Marked.Add(target, Marker);
        }

        internal static void Unmark(object target)
        {
            if (target != null) Marked.Remove(target);
        }

        internal static bool IsMirror(object target) =>
            target != null && Marked.TryGetValue(target, out _);
    }
}
