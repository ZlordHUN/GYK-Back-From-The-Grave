using System;
using System.Collections.Generic;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Logs each refusal of a guest's scene.write:v1 once (decision CS, note CS). The key is the refusal code, the scene,
    /// the graph, the node and its kind, so a repeated refusal of the same node is not logged again. Applied answers are
    /// not logged. The set is bounded: when it is full it is emptied, so a later refusal is logged again. Nothing is rolled
    /// back: the guest's own write has already run locally.
    /// </summary>
    internal sealed class SceneWriteAnswerLog
    {
        /// <summary>The most distinct refusals remembered before the set starts over.</summary>
        public const int MaximumRemembered = 256;

        private readonly Action<string> write;
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        public SceneWriteAnswerLog(Action<string> write)
        {
            this.write = write ?? throw new ArgumentNullException(nameof(write));
        }

        public int Remembered => seen.Count;

        /// <summary>Notes one answer. Returns true when a line was written.</summary>
        public bool Note(byte code, string scene, string graph, uint nodeIndex, string kind)
        {
            if (code == SceneWriteWire.AppliedCode)
                return false;
            string key = code.ToString(CultureInfo.InvariantCulture) + "|" + scene + "|" + graph + "|" +
                nodeIndex.ToString(CultureInfo.InvariantCulture) + "|" + kind;
            if (seen.Contains(key))
                return false;
            if (seen.Count >= MaximumRemembered)
                seen.Clear();
            seen.Add(key);
            write("scene write refused by the host: answer " + code.ToString(CultureInfo.InvariantCulture) + ", scene " +
                scene + ", graph " + graph + ", node " + nodeIndex.ToString(CultureInfo.InvariantCulture) + " (" + kind + ")");
            return true;
        }

        /// <summary>A line for a guest's writes that were dropped (a refused open start, or the queue's bound).</summary>
        public void NoteDropped(string scene, int count, string reason)
        {
            if (count <= 0)
                return;
            write("scene writes dropped for " + scene + ": " + count.ToString(CultureInfo.InvariantCulture) + " (" + reason + ")");
        }

        /// <summary>A session reset forgets what was logged.</summary>
        public void Clear()
        {
            seen.Clear();
        }
    }
}
