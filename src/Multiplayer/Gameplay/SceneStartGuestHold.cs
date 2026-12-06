using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's held name-started scene (decision 90, decision 91). The guest's prefix holds the start and
    /// returns at once; the approval handler runs the held start later under a one-use token. A refusal, a
    /// timeout or a reset drops the hold and nothing runs, so the parent graph continues as it does today.
    /// Only one hold is open at a time (a second start is Busy and is not sent).
    /// </summary>
    internal sealed class SceneStartGuestHold
    {
        /// <summary>Decision 91's approval window, in seconds (the owner's default, as the sermon start).</summary>
        public const float ApprovalWindowSeconds = 5f;

        public sealed class Held
        {
            public Held(string sceneId, byte[] nonce, object callingObject, object player, object onFinished, float startedAt)
            {
                SceneId = sceneId;
                Nonce = nonce;
                CallingObject = callingObject;
                Player = player;
                OnFinished = onFinished;
                StartedAt = startedAt;
            }

            public string SceneId { get; }
            public byte[] Nonce { get; }
            public object CallingObject { get; }
            public object Player { get; }
            /// <summary>Kept on an approved run: its On finished output fires when the child ends (decision CG a).</summary>
            public object OnFinished { get; }
            public float StartedAt { get; }

            /// <summary>
            /// A craft end's held start (decision 113, note FX): the station the native start runs on. Null for a named start,
            /// which runs as a global flow script.
            /// </summary>
            public object AttachTo { get; set; }
        }

        private Held pending;

        public bool HasPending => pending != null;

        /// <summary>Holds one start. False when another is already held (Busy), in which case the caller sends nothing.</summary>
        public bool TryHold(Held held)
        {
            if (held == null || pending != null)
                return false;
            pending = held;
            return true;
        }

        /// <summary>
        /// The host's answer for the held start. Only Accepted inside the window returns the held start to run
        /// under the one-use token; any other answer, or a late one, drops the hold and returns null.
        /// </summary>
        public Held Resolve(byte[] nonce, byte code, float now)
        {
            Held held = pending;
            if (held == null || !SameNonce(held.Nonce, nonce))
                return null;
            pending = null;
            if (code != SceneStartWire.AcceptedCode || now - held.StartedAt > ApprovalWindowSeconds)
                return null;
            return held;
        }

        /// <summary>Drops the hold when no answer came inside the window. Returns the dropped hold, if any.</summary>
        public Held Tick(float now)
        {
            if (pending == null || now - pending.StartedAt <= ApprovalWindowSeconds)
                return null;
            Held dropped = pending;
            pending = null;
            return dropped;
        }

        /// <summary>A session reset or a lost host drops the hold.</summary>
        public void Clear()
        {
            pending = null;
        }

        private static bool SameNonce(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The one-use token a guest's approved start carries (decision CG a). The prefix lets exactly one matching
    /// call through; a second call for the same scene is suppressed as today.
    /// </summary>
    internal sealed class SceneStartApprovedToken
    {
        private string sceneId;
        private byte[] nonce;
        private bool consumed = true;

        public void Set(string scene, byte[] pressNonce)
        {
            sceneId = scene;
            nonce = pressNonce;
            consumed = false;
        }

        public bool IsOpenFor(string scene)
        {
            return !consumed && string.Equals(sceneId, scene, StringComparison.Ordinal);
        }

        /// <summary>Consumes the token for the scene once. False when none is open for it.</summary>
        public bool TryConsume(string scene)
        {
            if (!IsOpenFor(scene))
                return false;
            consumed = true;
            return true;
        }

        public void Clear()
        {
            sceneId = null;
            nonce = null;
            consumed = true;
        }
    }
}
