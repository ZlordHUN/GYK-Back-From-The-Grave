using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's send of one open start (decisions 93 and CS, d-cov3c). The game calls it when a guest's copy of an
    /// open-route lobby-host scene starts (plain talk included), before the scene's first write can run. It sends one
    /// scene.start:v1 request of kind <see cref="SceneStartWire.OpenKind"/>, under the copy's press nonce, and opens the
    /// pending write token. The host's answer resolves the token: a committed acceptance sends the queued writes in order,
    /// and any other answer, a timeout or a failed send drops the queue as a refusal does.
    /// </summary>
    internal interface ISceneStartOpenTransport
    {
        /// <summary>The session generation the request is stamped with.</summary>
        ulong SessionEpoch { get; }

        /// <summary>Sends one request. The answer, or its failure, comes back once through onAnswer.</summary>
        bool Send(ActorOperationTriggerIdentity trigger, byte[] payload, Action<HostCommandOutcome> onAnswer);
    }

    internal sealed class SceneStartOpenAnnounce
    {
        private readonly SceneWriteGuestTokens tokens;
        private readonly SceneWriteGuestSender sender;
        private readonly ISceneStartOpenTransport transport;
        private readonly Func<ulong> nextSequence;

        public SceneStartOpenAnnounce(SceneWriteGuestTokens tokens, SceneWriteGuestSender sender,
            ISceneStartOpenTransport transport, Func<ulong> nextSequence)
        {
            this.tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
            this.nextSequence = nextSequence ?? throw new ArgumentNullException(nameof(nextSequence));
        }

        /// <summary>
        /// Sends the open start of one copy: one request per start, as the copy's prefix calls it once. A held open token of the
        /// scene is replaced. False when nothing was sent.
        /// </summary>
        public bool TryAnnounce(string scene, long callingObjectId, float x, float y, float z, string zoneId, byte[] nonce)
        {
            if (string.IsNullOrEmpty(scene) || !SceneWriteGuestTokens.IsNonce(nonce))
                return false;
            // A new start replaces the held open token of its scene (d-cov3c): the older copy ended without its completion,
            // or the runner starts it again. A token of another kind is kept, so the start is refused.
            if (tokens.TryGet(scene, out SceneWriteGuestToken held))
            {
                if (held.Source != SceneWriteTokenSource.OpenStart)
                    return false;
                tokens.CloseOpenStart(scene);
            }
            if (!SceneStartWire.TryEncodePayload(SceneStartWire.OpenKind, callingObjectId, x, y, z, zoneId,
                    transport.SessionEpoch, nextSequence(), nonce, scene, out byte[] payload) ||
                !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                return false;
            if (!tokens.TryBeginOpenStart(scene, nonce, out SceneWriteGuestToken _))
                return false;

            if (!transport.Send(trigger, payload, answer => sender.ResolveOpenStart(scene, nonce, IsAccepted(answer))))
            {
                tokens.CloseOpenStart(scene);
                return false;
            }

            return true;
        }

        /// <summary>True only for a committed acceptance (SceneStartWire.AcceptedCode). A timeout, a refusal or no answer is false.</summary>
        public static bool IsAccepted(HostCommandOutcome answer)
        {
            return answer != null && answer.Kind == HostCommandOutcomeKind.Completed && answer.Result != null &&
                answer.Result.Disposition == HostCommandDisposition.Committed &&
                SceneStartWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code) &&
                code == SceneStartWire.AcceptedCode;
        }
    }
}
