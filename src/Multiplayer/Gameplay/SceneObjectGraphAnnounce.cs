using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's send of one object-graph start (decision 116, note GG, slice s-body3a). When a guest's game starts a reviewed
    /// object graph on its object (body_spawn on body_spawn_o), the dialogue runs at once, as today. This sends one scene.start:v1
    /// request of kind <see cref="SceneStartWire.ObjectGraphKind"/> under a fresh press nonce, and opens the object's pending write
    /// token under its key (<see cref="SceneObjectGraphs.KeyOf"/>). The reviewed writes wait in that token's queue until the host
    /// answers: an accepted answer sends them in order, and any other answer drops them, as an open start does.
    /// </summary>
    internal sealed class SceneObjectGraphAnnounce
    {
        private readonly SceneWriteGuestTokens tokens;
        private readonly SceneWriteGuestSender sender;
        private readonly ISceneStartOpenTransport transport;
        private readonly Func<ulong> nextSequence;

        public SceneObjectGraphAnnounce(SceneWriteGuestTokens tokens, SceneWriteGuestSender sender,
            ISceneStartOpenTransport transport, Func<ulong> nextSequence)
        {
            this.tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
            this.nextSequence = nextSequence ?? throw new ArgumentNullException(nameof(nextSequence));
        }

        /// <summary>
        /// Sends the start of one reviewed object graph on one object. False, with nothing sent, for any other scene, a unique ID that
        /// is not positive, a malformed nonce, or a held token of another kind for the same object. A held object token of this kind
        /// is replaced by the new start.
        /// </summary>
        public bool TryAnnounce(string scene, long objectUniqueId, float x, float y, float z, string zoneId, byte[] nonce)
        {
            if (!SceneObjectGraphs.IsReviewedScene(scene) || objectUniqueId <= 0L || !SceneWriteGuestTokens.IsNonce(nonce))
                return false;
            string key = SceneObjectGraphs.KeyOf(scene, objectUniqueId);
            if (tokens.TryGet(key, out SceneWriteGuestToken held))
            {
                if (held.Source != SceneWriteTokenSource.OpenStart)
                    return false;
                tokens.CloseOpenStart(key);
            }

            if (!SceneStartWire.TryEncodePayload(SceneStartWire.ObjectGraphKind, objectUniqueId, x, y, z, zoneId,
                    transport.SessionEpoch, nextSequence(), nonce, scene, out byte[] payload) ||
                !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                return false;
            if (!tokens.TryBeginOpenStart(key, nonce, out SceneWriteGuestToken _))
                return false;

            if (!transport.Send(trigger, payload, answer => sender.ResolveOpenStart(key, nonce, SceneStartOpenAnnounce.IsAccepted(answer))))
            {
                tokens.CloseOpenStart(key);
                return false;
            }

            return true;
        }
    }
}
