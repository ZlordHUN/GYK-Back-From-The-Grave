using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Tracks the native chunk lock owned by one exact guest-walk operation.
    /// A callback from a retired route can release its own lock, but cannot
    /// remove a later operation registered for a reused native ID.
    /// </summary>
    internal sealed class NpcWalkChunkOwnership
    {
        private sealed class Entry
        {
            internal WorldGameObject Target;
            internal ChunkedGameObject Chunk;
            internal object Token;
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();

        internal object Register(long uniqueId, WorldGameObject target, ChunkedGameObject chunk)
        {
            if (uniqueId == 0L || target == null) return null;
            object token = new object();
            entries[uniqueId] = new Entry
            {
                Target = target,
                Chunk = chunk,
                Token = token
            };
            return token;
        }

        internal bool IsCurrent(long uniqueId, object token, WorldGameObject target)
        {
            return token != null && target != null &&
                   entries.TryGetValue(uniqueId, out Entry entry) &&
                   ReferenceEquals(entry.Token, token) &&
                   ReferenceEquals(entry.Target, target);
        }

        internal bool IsOwnedByDifferentTarget(long uniqueId, WorldGameObject target)
        {
            return entries.TryGetValue(uniqueId, out Entry entry) &&
                   !ReferenceEquals(entry.Target, target);
        }

        internal bool IsOwnedBy(long uniqueId, WorldGameObject target)
        {
            return target != null && entries.TryGetValue(uniqueId, out Entry entry) &&
                   ReferenceEquals(entry.Target, target);
        }

        internal bool TryGetCurrentToken(long uniqueId, WorldGameObject target,
            out object token)
        {
            token = null;
            if (target == null || !entries.TryGetValue(uniqueId, out Entry entry) ||
                !ReferenceEquals(entry.Target, target)) return false;
            token = entry.Token;
            return token != null;
        }

        internal bool TryRetire(long uniqueId, object token, WorldGameObject target,
            out ChunkedGameObject chunk)
        {
            chunk = null;
            if (!IsCurrent(uniqueId, token, target)) return false;
            Entry entry = entries[uniqueId];
            entries.Remove(uniqueId);
            chunk = entry.Chunk;
            return true;
        }

        internal bool TryRetireCurrent(long uniqueId, WorldGameObject target,
            out object token, out ChunkedGameObject chunk)
        {
            token = null;
            chunk = null;
            if (target == null || !entries.TryGetValue(uniqueId, out Entry entry) ||
                !ReferenceEquals(entry.Target, target)) return false;
            token = entry.Token;
            entries.Remove(uniqueId);
            chunk = entry.Chunk;
            return true;
        }

        internal bool TryRetireAny(long uniqueId, out WorldGameObject target,
            out ChunkedGameObject chunk)
        {
            target = null;
            chunk = null;
            if (!entries.TryGetValue(uniqueId, out Entry entry)) return false;
            entries.Remove(uniqueId);
            target = entry.Target;
            chunk = entry.Chunk;
            return true;
        }

        /// <summary>
        /// Retires every exact owner and returns only the chunks captured by those
        /// owners. Session resets use this before admitting work in the next sync
        /// lifecycle, so a cancelled native route cannot strand its movement lock.
        /// </summary>
        internal List<ChunkedGameObject> DrainOwnedChunks()
        {
            var chunks = new List<ChunkedGameObject>(entries.Count);
            foreach (Entry entry in entries.Values)
                if (entry.Chunk != null) chunks.Add(entry.Chunk);
            entries.Clear();
            return chunks;
        }
    }

}
