using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A FireEvent postfix removes the context its own prefix pushed. This
    /// remains correct when native callbacks unwind nested events out of order.
    /// </summary>
    internal sealed class NpcScheduleEventContextStack<TContext> where TContext : class
    {
        private readonly List<TContext> contexts = new List<TContext>();

        internal int Count => contexts.Count;

        internal TContext Top => contexts.Count == 0 ? null : contexts[contexts.Count - 1];

        internal void Push(TContext context)
        {
            if (context != null) contexts.Add(context);
        }

        internal bool RemoveExact(TContext context)
        {
            if (context == null) return false;
            for (int i = contexts.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(contexts[i], context)) continue;
                contexts.RemoveAt(i);
                return true;
            }
            return false;
        }

        internal void Clear() => contexts.Clear();
    }
}
