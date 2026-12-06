using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The writes a guest made while an open-start token was still waiting for the host's answer (decision 93 and the
    /// open-start route). Each write is a prepared scene.write:v1 request with its firing already numbered. The queue is
    /// bounded: a write past <see cref="MaximumQueuedWrites"/> is not kept and is counted as dropped. Nothing here is saved.
    /// </summary>
    internal sealed class SceneWriteOpenStartQueue
    {
        /// <summary>The most writes one open start may hold while it waits for its answer.</summary>
        public const int MaximumQueuedWrites = 32;

        private readonly List<SceneWriteRequest> queued = new List<SceneWriteRequest>();

        /// <summary>Writes kept and waiting.</summary>
        public int Count => queued.Count;

        /// <summary>Writes refused by the bound since the queue was made.</summary>
        public int Dropped { get; private set; }

        /// <summary>Keeps one write. False, and counted as dropped, when the queue is full or the request is missing.</summary>
        public bool TryEnqueue(SceneWriteRequest request)
        {
            if (request == null || queued.Count >= MaximumQueuedWrites)
            {
                Dropped++;
                return false;
            }

            queued.Add(request);
            return true;
        }

        /// <summary>The kept writes in the order they were made. The queue is emptied.</summary>
        public SceneWriteRequest[] Take()
        {
            SceneWriteRequest[] taken = queued.ToArray();
            queued.Clear();
            return taken;
        }

        /// <summary>The answer was a refusal: the kept writes are removed and nothing is sent. Returns how many were removed.</summary>
        public int Discard()
        {
            int removed = queued.Count;
            queued.Clear();
            return removed;
        }
    }
}
