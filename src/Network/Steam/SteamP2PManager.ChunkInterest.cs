using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Main-thread capture only. Use authenticated live movement, never a
        // reconnect save position, unpositioned ghost or Steam display name.
        internal OnlineChunkInterestCapture CaptureOnlineChunkInterest(int radiusX, int radiusY)
        {
            try
            {
                if (!ReferenceEquals(Instance, this) ||
                    OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true ||
                    OnlineCoopManager.Instance.IsHost != true ||
                    latestMovement.Count > OnlineChunkInterestSnapshot.MaxRegions)
                    return OnlineChunkInterestCapture.Empty;

                var regions = new List<ChunkInterestRegion>(OnlineChunkInterestSnapshot.MaxRegions);
                var peers = new List<OnlineChunkInterestCapture.Peer>(OnlineChunkInterestSnapshot.MaxRegions);
                foreach (var entry in latestMovement)
                {
                    var admission = entry.Value;
                    var sender = admission.Sender;
                    var sample = admission.Message;
                    var context = admission.Context;
                    if (context.Session?.Role != ActorOperationSessionRole.Host ||
                        !IsPlayerMovementCurrent(sender, sample) ||
                        !SteamIdCharacterResolver.TryResolve(sender, out var handle, out _) ||
                        !SteamIdCharacterResolver.TryCapture(handle, out var continuation, out _) ||
                        !OnlineChunkInterestSnapshot.TryRegion(sample.Position.x, sample.Position.y,
                            radiusX, radiusY, out var region)) continue;

                    var player = context.Online.GetRemotePlayerComponent(sender);
                    var actor = player?.wgo;
                    var root = context.Game.world_root;
                    if (player == null || actor == null || root == null) continue;
                    bool Current()
                    {
                        return player != null && actor != null && root != null &&
                            IsPlayerMovementCurrent(sender, sample) &&
                            ReferenceEquals(context.Online.GetRemotePlayerComponent(sender), player) &&
                            ReferenceEquals(player.wgo, actor) &&
                            SteamIdCharacterResolver.TryResume(continuation, out var resumed, out _) &&
                            ReferenceEquals(resumed, handle) && IsPlayerMovementCurrent(sender, sample);
                    }
                    if (!Current()) continue;
                    OnlineChunkInterestSnapshot.TryCreate(new[] { region }, out var peerRegion);
                    regions.Add(region);
                    peers.Add(new OnlineChunkInterestCapture.Peer(peerRegion, root, Current));
                }
                if (regions.Count == 0 || !OnlineChunkInterestSnapshot.TryCreate(regions.ToArray(), out var snapshot))
                    return OnlineChunkInterestCapture.Empty;
                return new OnlineChunkInterestCapture(snapshot, peers.ToArray());
            }
            catch (Exception) { return OnlineChunkInterestCapture.Empty; }
        }
    }

    // These leases never cross to the worker. Only their numeric Snapshot does.
    internal sealed class OnlineChunkInterestCapture
    {
        internal sealed class Peer
        {
            private readonly OnlineChunkInterestSnapshot region;
            private readonly Transform root;
            private readonly Func<bool> current;

            internal Peer(OnlineChunkInterestSnapshot region, Transform root, Func<bool> current)
            {
                this.region = region;
                this.root = root;
                this.current = current;
            }

            internal bool ContainsCurrent(ChunkedGameObject chunk)
            {
                if (!region.Contains(chunk.chunk_x_min, chunk.chunk_x_max, chunk.chunk_y_min, chunk.chunk_y_max))
                    return false;
                // ClearChunksList does not clear vanilla's pending visibility
                // list. Never extend activation onto an old/different world.
                return current() && root != null && chunk.transform.IsChildOf(root) && current();
            }
        }

        internal static readonly OnlineChunkInterestCapture Empty =
            new OnlineChunkInterestCapture(OnlineChunkInterestSnapshot.Empty, new Peer[0]);
        internal readonly OnlineChunkInterestSnapshot Snapshot;
        private readonly Peer[] peers;

        internal OnlineChunkInterestCapture(OnlineChunkInterestSnapshot snapshot, Peer[] peers)
        {
            Snapshot = snapshot;
            this.peers = (Peer[])peers.Clone();
        }

        internal bool ContainsCurrent(ChunkedGameObject chunk)
        {
            try
            {
                for (int i = 0; i < peers.Length; i++)
                    if (peers[i].ContainsCurrent(chunk)) return true;
            }
            catch (Exception) { /* A revoked/destroyed native target contributes no interest. */ }
            return false;
        }
    }
}
