using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>How a guest's write token was minted (decisions 90, 93 and CX).</summary>
    internal enum SceneWriteTokenSource : byte
    {
        /// <summary>The host approved this scene start (scene.start:v1), and the guest runs its copy under the press nonce.</summary>
        Approved = 1,
        /// <summary>The host accepted the sermon press (sermon.start:v1): the starter's write token for the pray graph.</summary>
        Sermon = 2,
        /// <summary>An open-start scene the guest started on its own game. Writes wait until the host answers.</summary>
        OpenStart = 3,
    }

    /// <summary>One live or pending write token of this guest, for one scene.</summary>
    internal sealed class SceneWriteGuestToken
    {
        private ulong lastFiring;

        public SceneWriteGuestToken(string scene, byte[] nonce, SceneWriteTokenSource source, bool open)
        {
            Scene = scene;
            Nonce = nonce;
            Source = source;
            IsOpen = open;
            Queue = new SceneWriteOpenStartQueue();
        }

        public string Scene { get; }

        /// <summary>The press nonce the token was minted with, the token the scene.write:v1 requests present.</summary>
        public byte[] Nonce { get; }

        public SceneWriteTokenSource Source { get; }

        /// <summary>False while an open-start token waits for the host's answer. Writes are queued, not sent.</summary>
        public bool IsOpen { get; private set; }

        /// <summary>The writes kept while the token waits. Empty for an open token.</summary>
        public SceneWriteOpenStartQueue Queue { get; }

        /// <summary>The next firing sequence of this token, starting at 1. Each write of the token takes one.</summary>
        public ulong NextFiring()
        {
            lastFiring++;
            return lastFiring;
        }

        /// <summary>The host accepted the open start. The caller takes the queued writes from <see cref="Queue"/> and sends them.</summary>
        internal void Open()
        {
            IsOpen = true;
        }
    }

    /// <summary>
    /// The guest's table of write tokens (decisions 90, 93 and CX, scene.write:v1). One token per scene: an approved start
    /// opens a token for its scene while the guest runs its copy, a sermon accept opens the pray token, and an open start
    /// opens a pending token whose writes wait for the host. A token is released when its copy ends, when a sermon token is
    /// replaced by the next accepted sermon, or at a session reset. Only the owner thread uses it. Nothing here is saved.
    /// </summary>
    internal sealed class SceneWriteGuestTokens
    {
        /// <summary>The scene name of the sermon's pray graph (PrayCraftGUI.OnPrayButtonPressed runs "pray").</summary>
        public const string SermonScene = "pray";

        /// <summary>The most tokens (open or pending) one guest holds at once. A start past the bound is refused.</summary>
        public const int MaximumTokens = 16;

        private readonly Dictionary<string, SceneWriteGuestToken> tokens = new Dictionary<string, SceneWriteGuestToken>(StringComparer.Ordinal);

        public int Count => tokens.Count;

        /// <summary>A press nonce is 16 bytes and never all zero, the same rule the scene.write:v1 wire applies.</summary>
        public static bool IsNonce(byte[] nonce)
        {
            if (nonce == null || nonce.Length != SceneWriteWire.TokenBytes)
                return false;
            foreach (byte b in nonce)
            {
                if (b != 0)
                    return true;
            }

            return false;
        }

        /// <summary>Opens the token of an approved start. False when the scene already holds a token or the nonce is malformed.</summary>
        public bool TryOpenApproved(string scene, byte[] nonce)
        {
            return TryAdd(scene, nonce, SceneWriteTokenSource.Approved, true, replace: false, out SceneWriteGuestToken _);
        }

        /// <summary>
        /// Opens the pray token of an accepted sermon. The next accepted sermon replaces the previous pray token, because the
        /// previous pray run has ended by then (one sermon per bishop week, decision 78).
        /// </summary>
        public bool TryOpenSermon(byte[] nonce)
        {
            return TryAdd(SermonScene, nonce, SceneWriteTokenSource.Sermon, true, replace: true, out SceneWriteGuestToken _);
        }

        /// <summary>Opens a pending token for an open-start scene. Its writes wait in its queue until <see cref="TryResolveOpenStart"/>.</summary>
        public bool TryBeginOpenStart(string scene, byte[] nonce, out SceneWriteGuestToken token)
        {
            return TryAdd(scene, nonce, SceneWriteTokenSource.OpenStart, false, replace: false, out token);
        }

        /// <summary>
        /// The host answered the open start. Accepted: the token opens and its queued writes are returned, in order, to be sent.
        /// Refused: the token is removed and the number of discarded writes is returned, with nothing to send.
        /// False when no pending open start matches the scene and nonce.
        /// </summary>
        public bool TryResolveOpenStart(string scene, byte[] nonce, bool accepted, out SceneWriteRequest[] toSend, out int discarded)
        {
            toSend = new SceneWriteRequest[0];
            discarded = 0;
            if (!TryGet(scene, out SceneWriteGuestToken token) || token.IsOpen || !SameBytes(token.Nonce, nonce))
                return false;
            if (accepted)
            {
                token.Open();
                toSend = token.Queue.Take();
            }
            else
            {
                discarded = token.Queue.Discard();
                tokens.Remove(scene);
            }

            return true;
        }

        /// <summary>
        /// The copy of an open start ended: its open-start token is released (d-cov3c). An approved or sermon token of the
        /// scene is kept, because only its own copy's end releases it.
        /// </summary>
        public void CloseOpenStart(string scene)
        {
            if (TryGet(scene, out SceneWriteGuestToken token) && token.Source == SceneWriteTokenSource.OpenStart)
                tokens.Remove(scene);
        }

        /// <summary>The live or pending token of this scene, if any.</summary>
        public bool TryGet(string scene, out SceneWriteGuestToken token)
        {
            token = null;
            return !string.IsNullOrEmpty(scene) && tokens.TryGetValue(scene, out token);
        }

        /// <summary>A snapshot of every token, open or pending. Used to find the scene a write belongs to.</summary>
        public List<SceneWriteGuestToken> Snapshot()
        {
            return new List<SceneWriteGuestToken>(tokens.Values);
        }

        /// <summary>
        /// The pray graph finished on this guest: the sermon's pray token is released (the sermon lifetime fix). A token of
        /// another source, or of another scene, is kept.
        /// </summary>
        public void CloseSermon()
        {
            if (TryGet(SermonScene, out SceneWriteGuestToken token) && token.Source == SceneWriteTokenSource.Sermon)
                tokens.Remove(SermonScene);
        }

        /// <summary>
        /// The pray graph finished on this guest and the guest is about to end the host's pray copy: the live sermon token is
        /// removed and its press nonce is returned, once. False, with nothing removed, when there is no pray token or the pray
        /// token is of another source (an open start is released by its own end, an approved start by its own copy).
        /// </summary>
        public bool TryTakeSermon(out byte[] nonce)
        {
            nonce = null;
            if (!TryGet(SermonScene, out SceneWriteGuestToken token) || token.Source != SceneWriteTokenSource.Sermon)
                return false;
            nonce = (byte[])token.Nonce.Clone();
            tokens.Remove(SermonScene);
            return true;
        }

        /// <summary>The copy of this scene under this nonce ended: its token is released. A token under another nonce is kept.</summary>
        public void Close(string scene, byte[] nonce)
        {
            if (TryGet(scene, out SceneWriteGuestToken token) && SameBytes(token.Nonce, nonce))
                tokens.Remove(scene);
        }

        /// <summary>A session reset: every token is released.</summary>
        public void Clear()
        {
            tokens.Clear();
        }

        private bool TryAdd(string scene, byte[] nonce, SceneWriteTokenSource source, bool open, bool replace,
            out SceneWriteGuestToken token)
        {
            token = null;
            if (string.IsNullOrEmpty(scene) || !IsNonce(nonce))
                return false;
            if (tokens.ContainsKey(scene))
            {
                if (!replace)
                    return false;
                tokens.Remove(scene);
            }

            if (tokens.Count >= MaximumTokens)
                return false;
            token = new SceneWriteGuestToken(scene, (byte[])nonce.Clone(), source, open);
            tokens[scene] = token;
            return true;
        }

        internal static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }

            return true;
        }
    }
}
