using System;
using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's session-only ledger of accepted scene writes (decision 90, scene.write:v1). It keeps, per press token,
    /// the scene, the runner and the (node, firing) pairs already written, so one node firing is written once. Each token
    /// is bounded by <see cref="MaximumWritesPerToken"/>. An entry is released when its copy of the scene ends, which the
    /// book raises for a scene's end and for a runner who leaves. Nothing here is saved: a session reset builds a new one.
    /// </summary>
    internal sealed class SceneWriteLedger
    {
        /// <summary>The most accepted writes one token may record. A refused write is not recorded.</summary>
        public const int MaximumWritesPerToken = 256;

        private static readonly byte[] HoldDomain = Encoding.ASCII.GetBytes("gkcoop.host-command.scene-write.hold.v1\0");

        private sealed class TokenEntry
        {
            public TokenEntry(ulong runner, string scene, HostCommandResourceKey key)
            {
                Runner = runner;
                Scene = scene;
                Key = key;
                Writes = new HashSet<string>(StringComparer.Ordinal);
                SpawnedIds = new Dictionary<string, long>(StringComparer.Ordinal);
            }

            public ulong Runner { get; }
            public string Scene { get; }
            public HostCommandResourceKey Key { get; }
            public HashSet<string> Writes { get; }

            /// <summary>The canonical object ID an applied spawn of a recorded write created (note DE). Kept for the resends.</summary>
            public Dictionary<string, long> SpawnedIds { get; }
        }

        private readonly Dictionary<string, TokenEntry> tokens = new Dictionary<string, TokenEntry>(StringComparer.Ordinal);

        public int TokenCount => tokens.Count;

        /// <summary>
        /// The hold key of one token: the Interaction family, over the token alone. Two runners' tokens never share a key,
        /// so one runner's writes serialize only against that runner's own writes. False for a token that is not 16 bytes.
        /// </summary>
        public static bool TryKeyOf(byte[] token, out HostCommandResourceKey key)
        {
            key = default(HostCommandResourceKey);
            if (token == null || token.Length != SceneWriteWire.TokenBytes)
                return false;
            var tuple = new byte[HoldDomain.Length + token.Length];
            Buffer.BlockCopy(HoldDomain, 0, tuple, 0, HoldDomain.Length);
            Buffer.BlockCopy(token, 0, tuple, HoldDomain.Length, token.Length);
            return HostCommandResourceKey.TryCreate(HostCommandFamily.Interaction, tuple, out key);
        }

        /// <summary>True when this token already wrote this node for this firing.</summary>
        public bool Contains(byte[] token, string scene, uint node, ulong firing)
        {
            TokenEntry entry;
            return token != null && tokens.TryGetValue(TokenName(token), out entry) &&
                entry.Scene == scene && entry.Writes.Contains(WriteName(node, firing));
        }

        /// <summary>
        /// Keeps the canonical object ID an applied spawn created, for the write this token recorded for this node and firing.
        /// A resend of that write is answered with the same ID (note DE). False when the write is not recorded.
        /// </summary>
        public bool NoteSpawnedId(byte[] token, string scene, uint node, ulong firing, long spawnedId)
        {
            TokenEntry entry;
            if (token == null || spawnedId <= 0L || !tokens.TryGetValue(TokenName(token), out entry) || entry.Scene != scene)
                return false;
            string write = WriteName(node, firing);
            if (!entry.Writes.Contains(write))
                return false;
            entry.SpawnedIds[write] = spawnedId;
            return true;
        }

        /// <summary>The canonical object ID kept for this recorded write, when an applied spawn created one.</summary>
        public bool TryGetSpawnedId(byte[] token, string scene, uint node, ulong firing, out long spawnedId)
        {
            spawnedId = 0L;
            TokenEntry entry;
            return token != null && tokens.TryGetValue(TokenName(token), out entry) && entry.Scene == scene &&
                entry.SpawnedIds.TryGetValue(WriteName(node, firing), out spawnedId) && spawnedId > 0L;
        }

        /// <summary>The number of writes this token has recorded. Zero for a token with no entry.</summary>
        public int CountFor(byte[] token)
        {
            TokenEntry entry;
            return token != null && tokens.TryGetValue(TokenName(token), out entry) ? entry.Writes.Count : 0;
        }

        /// <summary>
        /// Records one accepted write. False when the token is malformed, when this node and firing were already written,
        /// or when the token is at its bound. A write for a token held by another scene or runner is refused.
        /// </summary>
        public bool TryRecord(ulong runner, string scene, byte[] token, uint node, ulong firing)
        {
            if (runner == 0UL || string.IsNullOrEmpty(scene) || firing == 0UL || !TryKeyOf(token, out HostCommandResourceKey key))
                return false;
            string name = TokenName(token);
            TokenEntry entry;
            if (!tokens.TryGetValue(name, out entry))
            {
                entry = new TokenEntry(runner, scene, key);
                tokens[name] = entry;
            }
            else if (entry.Runner != runner || entry.Scene != scene)
            {
                return false;
            }

            string write = WriteName(node, firing);
            if (entry.Writes.Contains(write) || entry.Writes.Count >= MaximumWritesPerToken)
                return false;
            entry.Writes.Add(write);
            return true;
        }

        /// <summary>
        /// Releases one reservation made by <see cref="TryRecord"/>, for a write whose applier refused before it changed any state.
        /// Only the runner and the scene that reserved it may release it. A reservation whose applier may have changed state is
        /// never released, so a resend cannot apply it twice.
        /// </summary>
        public bool Release(ulong runner, string scene, byte[] token, uint node, ulong firing)
        {
            TokenEntry entry;
            if (token == null || !tokens.TryGetValue(TokenName(token), out entry) || entry.Runner != runner || entry.Scene != scene)
                return false;
            string write = WriteName(node, firing);
            entry.SpawnedIds.Remove(write);
            return entry.Writes.Remove(write);
        }

        /// <summary>The hold key recorded for a token, when the token has an entry.</summary>
        public bool TryHoldKeyOf(byte[] token, out HostCommandResourceKey key)
        {
            key = default(HostCommandResourceKey);
            TokenEntry entry;
            if (token == null || !tokens.TryGetValue(TokenName(token), out entry))
                return false;
            key = entry.Key;
            return true;
        }

        /// <summary>The copy of this scene under this token ended: its entry is released.</summary>
        public void ReleaseToken(string scene, byte[] token)
        {
            if (token == null)
                return;
            string name = TokenName(token);
            TokenEntry entry;
            if (tokens.TryGetValue(name, out entry) && entry.Scene == scene)
                tokens.Remove(name);
        }

        /// <summary>The session ended: every entry is released. A new session starts with an empty ledger.</summary>
        public void Clear()
        {
            tokens.Clear();
        }

        /// <summary>The runner left: every entry it holds is released.</summary>
        public void ReleaseRunner(ulong runner)
        {
            var released = new List<string>();
            foreach (KeyValuePair<string, TokenEntry> pair in tokens)
            {
                if (pair.Value.Runner == runner)
                    released.Add(pair.Key);
            }

            foreach (string name in released)
                tokens.Remove(name);
        }

        private static string TokenName(byte[] token)
        {
            return BitConverter.ToString(token);
        }

        private static string WriteName(uint node, ulong firing)
        {
            return node.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                firing.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
