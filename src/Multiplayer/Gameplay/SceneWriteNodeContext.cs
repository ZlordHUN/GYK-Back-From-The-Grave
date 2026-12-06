using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One node of one flow graph whose flow input is running on the guest (decision CS, note CS). The graph is the asset
    /// name, the node index is the NodeCanvas ID the host's node index reads (<see cref="Operations.SceneWriteNodeIndex"/>),
    /// and the kind is the node's class name.
    /// </summary>
    internal readonly struct SceneWriteNodeFrame
    {
        public SceneWriteNodeFrame(string graph, uint nodeIndex, string kind)
            : this(graph, nodeIndex, kind, null)
        {
        }

        public SceneWriteNodeFrame(string graph, uint nodeIndex, string kind, object node)
        {
            Graph = graph;
            NodeIndex = nodeIndex;
            Kind = kind;
            Node = node;
        }

        public string Graph { get; }
        public uint NodeIndex { get; }
        public string Kind { get; }

        /// <summary>The running node itself, for the glue that reads its ports. Never read by the pure parts.</summary>
        public object Node { get; }

        /// <summary>True when the frame names a graph and a kind.</summary>
        public bool IsValid => !string.IsNullOrEmpty(Graph) && !string.IsNullOrEmpty(Kind);
    }

    /// <summary>
    /// The guest's current-node context: a bounded stack of the nodes whose flow inputs are running. The game's flow
    /// input is the one place every node's work starts (FlowNode.AddFlowInput builds each FlowInput with its handler, and
    /// FlowOutput.Call invokes it synchronously), so a nested node pushes its frame above its caller's and pops it when
    /// its handler returns. Only the owner thread (the Unity main thread) may enter or leave, and a refused entry is not
    /// pushed. Nothing here is saved, and <see cref="Clear"/> runs at each session reset and scene end.
    /// </summary>
    internal sealed class SceneWriteNodeContext
    {
        /// <summary>The deepest nesting kept. A deeper entry is refused, so its handler still runs but writes from it are not sent.</summary>
        public const int MaximumDepth = 64;

        private readonly int ownerThreadId;
        private readonly List<SceneWriteNodeFrame> frames = new List<SceneWriteNodeFrame>();

        public SceneWriteNodeContext(int ownerThreadId)
        {
            this.ownerThreadId = ownerThreadId;
        }

        public int Depth => frames.Count;

        /// <summary>True while a node's flow input is running on the owner thread.</summary>
        public bool HasCurrent => frames.Count > 0;

        /// <summary>The innermost running node. The default frame (no graph) when none runs.</summary>
        public SceneWriteNodeFrame Current => frames.Count > 0 ? frames[frames.Count - 1] : default(SceneWriteNodeFrame);

        /// <summary>
        /// Pushes one frame. Returns the depth before the push, which <see cref="Exit"/> restores, or -1 when the frame is not
        /// pushed: another thread, an invalid frame, or a full stack.
        /// </summary>
        public int TryEnter(SceneWriteNodeFrame frame, int threadId)
        {
            if (threadId != ownerThreadId || !frame.IsValid || frames.Count >= MaximumDepth)
                return -1;
            int before = frames.Count;
            frames.Add(frame);
            return before;
        }

        /// <summary>
        /// Pops every frame above the depth that <see cref="TryEnter"/> returned, so a node that exits early or throws
        /// cannot leave its frame behind. A depth that is negative, above the stack, or entered on another thread does nothing.
        /// </summary>
        public void Exit(int depthBefore, int threadId)
        {
            if (threadId != ownerThreadId || depthBefore < 0 || depthBefore > frames.Count)
                return;
            frames.RemoveRange(depthBefore, frames.Count - depthBefore);
        }

        /// <summary>Drops every frame: a session reset or a scene's end.</summary>
        public void Clear()
        {
            frames.Clear();
        }
    }
}
