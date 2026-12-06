using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's session-only book for scene.start:v1 (decisions 89-92). It keeps, for one session generation, the
    /// last sequence and the seen nonces of each sender, the one copy of each scene under way, and the approvals
    /// committed but not yet delivered (<see cref="TryApprove"/> stages one; <see cref="SceneStartDispatch"/> sends it
    /// or revokes it). Nothing here is saved: a session reset clears all of it.
    /// </summary>
    internal sealed class SceneStartBook
    {
        /// <summary>The scene name of the sermon's pray graph. A sermon win registers the starter's pray token under it (decision 96).</summary>
        public const string SermonScene = "pray";

        private const int PressNonceBytes = 16;

        /// <summary>An approval committed in this book, waiting for its answer to be committed before the notice goes out.</summary>
        public sealed class PendingApproval
        {
            public PendingApproval(ulong runner, string scene, byte[] nonce, ulong generation, ulong sequence)
            {
                Runner = runner;
                Scene = scene;
                Nonce = nonce;
                Generation = generation;
                Sequence = sequence;
            }

            public ulong Runner { get; }
            public string Scene { get; }
            public byte[] Nonce { get; }
            public ulong Generation { get; }
            public ulong Sequence { get; }
        }

        private readonly ulong generation;
        private readonly Dictionary<ulong, ulong> lastSequence = new Dictionary<ulong, ulong>();
        private readonly HashSet<string> seenNonces = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, ulong> running = new Dictionary<string, ulong>(StringComparer.Ordinal);
        // The press nonce of each running copy: the token that the runner's scene.write:v1 requests present (decision 90).
        private readonly Dictionary<string, byte[]> runningNonce = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingApproval> pending = new Dictionary<string, PendingApproval>(StringComparer.Ordinal);
        // The host clock of each minted object token, read by the backstop (slice s-body3b).
        private readonly Dictionary<string, float> objectGraphMintedAt = new Dictionary<string, float>(StringComparer.Ordinal);
        // The open copy records of this session, keyed by copy key, with the host clock they were minted at (slice g-life1, note GH).
        // A null clock means the host had none to read: such a record has no backstop. Every key here is also in running.
        private readonly Dictionary<string, float?> openStartMintedAt = new Dictionary<string, float?>(StringComparer.Ordinal);
        private ulong approvalSequence;

        public SceneStartBook(ulong sessionGeneration)
        {
            if (sessionGeneration == 0UL)
                throw new ArgumentOutOfRangeException(nameof(sessionGeneration));
            generation = sessionGeneration;
        }

        public ulong Generation => generation;

        /// <summary>
        /// Raised once a running copy ends (its end came back, or its runner left): the scene, the runner and the copy's
        /// token. Session-only holders of the token, such as the scene write ledger, release their entries here.
        /// </summary>
        public event Action<string, ulong, byte[]> SceneEnded;

        /// <summary>True when the sequence advances the sender's last one and the nonce was not seen in this generation.</summary>
        public bool IsFresh(ulong sender, ulong requestGeneration, ulong sequence, byte[] nonce, out bool sequenceAdvances, out bool nonceFresh)
        {
            sequenceAdvances = !lastSequence.TryGetValue(sender, out ulong last) || sequence > last;
            nonceFresh = nonce != null && !seenNonces.Contains(Key(sender, nonce));
            return requestGeneration == generation && sequenceAdvances && nonceFresh;
        }

        /// <summary>Notes a request the host has decided, so a resend or a replay is stale.</summary>
        public void NoteRequest(ulong sender, ulong sequence, byte[] nonce)
        {
            lastSequence[sender] = sequence;
            if (nonce != null)
                seenNonces.Add(Key(sender, nonce));
        }

        /// <summary>True when another runner's copy of the scene is under way (a copy of the same runner does not count).</summary>
        public bool IsUnderWayByOther(ulong runner, string sceneId)
        {
            return running.TryGetValue(sceneId, out ulong holder) && holder != runner;
        }

        /// <summary>True when the scene is already running for another copy (the host's own, or another guest's).</summary>
        public bool IsUnderWay(string sceneId)
        {
            return running.ContainsKey(sceneId);
        }

        /// <summary>
        /// Commits an approval: the scene is under way for this runner, and the approval is staged for delivery. It is
        /// refused when a copy of the scene is already under way or an approval of it is still staged.
        /// </summary>
        public bool TryApprove(ulong runner, string sceneId, byte[] nonce, out ulong approvalNumber)
        {
            approvalNumber = 0UL;
            if (runner == 0UL || string.IsNullOrEmpty(sceneId) || nonce == null || running.ContainsKey(sceneId) ||
                pending.ContainsKey(sceneId))
                return false;
            approvalSequence++;
            approvalNumber = approvalSequence;
            running[sceneId] = runner;
            runningNonce[sceneId] = (byte[])nonce.Clone();
            pending[sceneId] = new PendingApproval(runner, sceneId, nonce, generation, approvalNumber);
            return true;
        }

        /// <summary>
        /// Commits an open start (decisions 93 and CS, d-cov3c): the runner's copy of the scene is under way under its token,
        /// as an approval is. Nothing is staged, so no approval notice goes to the members and no observer gets a token. It is
        /// refused when a copy of the scene is already under way or staged. The record is an open copy record: it ends with the
        /// guest's end (<see cref="ReleaseOpenStart"/>), the runner's departure, or the backstop (<see cref="ExpireOpenStarts"/>).
        /// </summary>
        public bool TryBeginOpen(ulong runner, string sceneId, byte[] nonce, float? now)
        {
            if (runner == 0UL || string.IsNullOrEmpty(sceneId) || nonce == null || pending.ContainsKey(sceneId))
                return false;
            // The runner's own older copy of the open scene ends first (d-cov3c): its copy ended without a completion, or it
            // was replaced by a new start. Another runner's copy is never ended this way.
            if (running.TryGetValue(sceneId, out ulong holder))
            {
                if (holder != runner)
                    return false;
                EndScene(sceneId);
            }

            running[sceneId] = runner;
            runningNonce[sceneId] = (byte[])nonce.Clone();
            openStartMintedAt[sceneId] = now;
            return true;
        }

        /// <summary>
        /// Releases the runner's open copy record for this copy key, when the guest's open copy of the scene ended (slice g-life1,
        /// note GH). Only the runner's own open record is released, once: a named record, another runner's record, or no record
        /// changes nothing and returns false. Nothing is held.
        /// </summary>
        public bool ReleaseOpenStart(ulong runner, string copyKey, byte[] targetStartNonce)
        {
            if (runner == 0UL || string.IsNullOrEmpty(copyKey) || !openStartMintedAt.ContainsKey(copyKey) ||
                !IsApprovedRunner(runner, copyKey) || !IsLiveToken(runner, copyKey, targetStartNonce))
                return false;
            EndScene(copyKey);
            return true;
        }

        /// <summary>
        /// Ends every open copy record that is older than the backstop (<see cref="SceneObjectGraphs.BackstopSeconds"/>) at
        /// <paramref name="now"/>, for a guest whose end never came (a talk that never becomes a synced cutscene, for example).
        /// A record with no clock is not expired. Returns how many were ended.
        /// </summary>
        public int ExpireOpenStarts(float now)
        {
            var expired = new List<string>();
            foreach (KeyValuePair<string, float?> pair in openStartMintedAt)
            {
                if (pair.Value.HasValue && now - pair.Value.Value > SceneObjectGraphs.BackstopSeconds)
                    expired.Add(pair.Key);
            }

            foreach (string key in expired)
                EndScene(key);
            return expired.Count;
        }

        /// <summary>
        /// Mints the token of one reviewed object graph (decision 116, note GG): the runner's run of the object runs under this
        /// press nonce. The key is the object's (<see cref="SceneObjectGraphs.KeyOf"/>), so one token exists per object per run:
        /// a token that is live or staged for the key refuses the mint, for the same runner too. Nothing is staged, so no approval
        /// notice goes to the members. It ends when the runner leaves (<see cref="ReleaseRunner"/>), when the guest's end arrives
        /// (<see cref="ReleaseObjectGraph"/>), or when the backstop expires it (<see cref="ExpireObjectGraphs"/>).
        /// </summary>
        public bool TryMintObjectGraph(ulong runner, string key, byte[] nonce, float now)
        {
            if (runner == 0UL || !SceneObjectGraphs.IsObjectKey(key) || nonce == null || running.ContainsKey(key) ||
                pending.ContainsKey(key))
                return false;
            running[key] = runner;
            runningNonce[key] = (byte[])nonce.Clone();
            objectGraphMintedAt[key] = now;
            return true;
        }

        /// <summary>
        /// Releases the runner's object token when the guest's run of the reviewed graph ended (slice s-body3b, kind 11).
        /// Only the runner's live token with the exact original start nonce is released; a replacement run, another runner's
        /// token, or no token changes nothing.
        /// </summary>
        public bool ReleaseObjectGraph(ulong runner, string key, byte[] targetStartNonce)
        {
            if (runner == 0UL || !SceneObjectGraphs.IsObjectKey(key) ||
                !IsLiveToken(runner, key, targetStartNonce))
                return false;
            EndScene(key);
            return true;
        }

        /// <summary>
        /// Ends every minted object token that is older than the backstop (<see cref="SceneObjectGraphs.BackstopSeconds"/>) at
        /// <paramref name="now"/>, for a guest whose end never came. Returns how many were ended.
        /// </summary>
        public int ExpireObjectGraphs(float now)
        {
            var expired = new List<string>();
            foreach (KeyValuePair<string, float> pair in objectGraphMintedAt)
            {
                if (now - pair.Value > SceneObjectGraphs.BackstopSeconds)
                    expired.Add(pair.Key);
            }

            foreach (string key in expired)
                EndScene(key);
            return expired.Count;
        }

        /// <summary>True when the runner holds the live token of this object key (slice s-body3b).</summary>
        public bool IsLiveObjectGraph(ulong runner, string key)
        {
            return SceneObjectGraphs.IsObjectKey(key) && IsApprovedRunner(runner, key);
        }

        /// <summary>Takes the staged approval of this sender, if any. The approval leaves the book's pending set.</summary>
        public bool TryTakePending(ulong sender, out PendingApproval approval)
        {
            approval = null;
            foreach (KeyValuePair<string, PendingApproval> pair in pending)
            {
                if (pair.Value.Runner != sender)
                    continue;
                approval = pair.Value;
                pending.Remove(pair.Key);
                return true;
            }

            return false;
        }

        /// <summary>The scene's copy has ended (its end came back or the runner left). Frees the copy for the next request.</summary>
        public void EndScene(string sceneId)
        {
            pending.Remove(sceneId);
            if (!running.TryGetValue(sceneId, out ulong runner))
                return;
            byte[] token = runningNonce.TryGetValue(sceneId, out byte[] held) ? held : null;
            running.Remove(sceneId);
            runningNonce.Remove(sceneId);
            objectGraphMintedAt.Remove(sceneId);
            openStartMintedAt.Remove(sceneId);
            SceneEnded?.Invoke(sceneId, runner, token);
        }

        /// <summary>
        /// True when a sermon win can register its pray token now: the starter is a real member and the press nonce is well
        /// formed (decision 96, note CY). Changes nothing. The host checks it before it writes its own flag.
        /// </summary>
        public bool WouldRegisterSermon(ulong runner, byte[] nonce)
        {
            if (runner == 0UL || nonce == null || nonce.Length != PressNonceBytes)
                return false;
            foreach (byte b in nonce)
            {
                if (b != 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Registers the starter's pray token when the host accepts a sermon (decision 96, note CY): the runner's copy of the
        /// pray graph runs under its press nonce, so its scene.write:v1 requests are live. The previous accepted sermon's pray
        /// copy ends first, which releases its tokens, as the guest's own token is replaced. Nothing is staged, so no approval
        /// notice goes to the members. False, with nothing changed, when <see cref="WouldRegisterSermon"/> is false.
        /// </summary>
        public bool TryRegisterSermon(ulong runner, string sceneId, byte[] nonce)
        {
            if (string.IsNullOrEmpty(sceneId) || !WouldRegisterSermon(runner, nonce))
                return false;
            EndScene(sceneId);
            running[sceneId] = runner;
            runningNonce[sceneId] = (byte[])nonce.Clone();
            return true;
        }

        /// <summary>
        /// Ends the starter's pray copy when its sermon is given back (decision 96): the token is live under this nonce, so
        /// the copy's writes stop. Changes nothing when the token is not the runner's live token.
        /// </summary>
        public bool ReleaseSermon(ulong runner, string sceneId, byte[] nonce)
        {
            if (string.IsNullOrEmpty(sceneId) || !IsLiveToken(runner, sceneId, nonce))
                return false;
            EndScene(sceneId);
            return true;
        }

        /// <summary>
        /// True when the runner holds the live copy of the scene under this token: the copy is running for that runner,
        /// and the token is the press nonce it was approved with (decision 90, the token that scene.write:v1 presents).
        /// </summary>
        public bool IsLiveToken(ulong runner, string sceneId, byte[] nonce)
        {
            if (nonce == null || !running.TryGetValue(sceneId, out ulong holder) || holder != runner)
                return false;
            return runningNonce.TryGetValue(sceneId, out byte[] held) && SameBytes(held, nonce);
        }

        private static bool SameBytes(byte[] left, byte[] right)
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

        /// <summary>The runner's copies end: the runner's scene ended on this machine, or the runner left.</summary>
        public void EndRunner(ulong runner)
        {
            var ended = new List<string>();
            foreach (KeyValuePair<string, ulong> pair in running)
            {
                if (pair.Value == runner)
                    ended.Add(pair.Key);
            }

            foreach (string scene in ended)
                EndScene(scene);
        }

        /// <summary>A member left: its copies end and its last sequence is forgotten.</summary>
        public void ReleaseRunner(ulong runner)
        {
            EndRunner(runner);
            lastSequence.Remove(runner);
        }

        public bool IsApprovedRunner(ulong runner, string sceneId)
        {
            return running.TryGetValue(sceneId, out ulong holder) && holder == runner;
        }

        private static string Key(ulong sender, byte[] nonce)
        {
            return sender.ToString() + ":" + BitConverter.ToString(nonce);
        }
    }
}
