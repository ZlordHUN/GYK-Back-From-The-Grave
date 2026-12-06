using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The bound session as the receiver sees it for one frame. The token is opaque: the authority hands the same
    /// object back to <see cref="IGuestPresentationAuthority.IsSessionCurrent"/> after any step that can run game or
    /// transport callbacks.
    /// </summary>
    internal struct GuestPresentationSession
    {
        internal ulong LocalSteamId;
        internal ulong HostSteamId;
        internal ulong Epoch;
        internal bool LocalIsHost;
        internal object Token;
    }

    /// <summary>
    /// The live facts the guest presentation lane needs and nothing else. The transport implements it
    /// (SteamP2PManager.GuestPresentation.cs); the suites implement it with a scripted double, so every refusal the
    /// receiver makes can be tested without Steam.
    /// </summary>
    internal interface IGuestPresentationAuthority
    {
        /// <summary>The bound session this machine is in, or false when none is bound.</summary>
        bool TryGetSession(out GuestPresentationSession session);

        /// <summary>Passive re-proof that the session obtained by <see cref="TryGetSession"/> is still the bound one.</summary>
        bool IsSessionCurrent(GuestPresentationSession session);

        /// <summary>
        /// True only for a remote lobby member that finished admission and has not been released. The host is a
        /// member too: the receiver, not this question, refuses it.
        /// </summary>
        bool IsAdmittedRemoteMember(ulong steamId);

        /// <summary>True when the nonce is the one the transport has bound and advertised for this peer right now.</summary>
        bool IsCurrentRemoteNonce(ulong steamId, ulong nonce);
    }

    /// <summary>What the receiver did with one frame. Values are pinned: appended, never renumbered.</summary>
    internal enum GuestPresentationOutcome : byte
    {
        Applied = 0,
        NoContext = 1,
        NoSession = 2,
        LocalIsHost = 3,
        SenderIsLocal = 4,
        SenderIsHost = 5,
        MalformedFrame = 6,
        OriginMismatch = 7,
        WrongEpoch = 8,
        NotAdmitted = 9,
        StaleNonce = 10,
        StaleSequence = 11,
        FloorFull = 12,
        BadPresentation = 13,
        NoTarget = 14,
        ContextChanged = 15,
        ApplyRefused = 16
    }

    /// <summary>
    /// Receives the guest presentation lane (opcode 138) on a client. A client takes the frame only from an admitted
    /// remote member that is not the host, whose body names that same member as its origin, on the epoch of the bound
    /// session, under the sender's current transport nonce and above that origin's floor. An accepted frame becomes
    /// the same immutable presentation the host's parity snapshot produces and goes through
    /// <see cref="RemotePlayerParityPresentationRouter.TryApply"/>, so the avatar, the arbiter's pose stamp, the action
    /// receipt and the passive area facts follow one path for every source. Nothing campaign-owned is read or written.
    /// </summary>
    internal sealed class GuestPresentationReceiver
    {
        /// <summary>A lobby holds at most four players. More origins than this are never admitted members.</summary>
        internal const int MaxFloors = 8;

        private sealed class Floor
        {
            internal ulong Nonce;
            internal ulong Sequence;
        }

        // The per-origin floor: the newest sequence this client has accepted from each origin, under the transport
        // nonce it was accepted with. Released with the peer (ReleasePeer) and with the sync (Clear).
        private readonly Dictionary<ulong, Floor> floorByOrigin = new Dictionary<ulong, Floor>();

        internal int FloorCount => floorByOrigin.Count;

        /// <summary>The newest accepted sequence of an origin under a nonce, or zero when none is held for it.</summary>
        internal ulong FloorSequence(ulong origin, ulong nonce)
        {
            return floorByOrigin.TryGetValue(origin, out Floor floor) && floor.Nonce == nonce ? floor.Sequence : 0UL;
        }

        /// <summary>Forgets one origin's floor. The next frame of a current nonce starts its order again.</summary>
        internal bool ReleasePeer(ulong steamId)
        {
            return steamId != 0UL && floorByOrigin.Remove(steamId);
        }

        /// <summary>Forgets every floor (sync disabled, session ended).</summary>
        internal void Clear()
        {
            floorByOrigin.Clear();
        }

        internal GuestPresentationOutcome Receive(
            IGuestPresentationAuthority authority,
            OnlineCoopManager manager,
            ulong senderSteamId,
            byte[] body,
            IDictionary<ulong, RemotePlayerParityActionReceipt> actionReceipts)
        {
            if (authority == null || manager == null || actionReceipts == null)
                return GuestPresentationOutcome.NoContext;

            // The local role comes first and before the body is read: the host never takes this lane, and a client
            // never takes it from the host (the host's own presentation arrives in its parity snapshot).
            if (!authority.TryGetSession(out GuestPresentationSession session) ||
                session.Epoch == 0UL || session.LocalSteamId == 0UL || session.HostSteamId == 0UL)
                return GuestPresentationOutcome.NoSession;
            if (session.LocalIsHost || session.LocalSteamId == session.HostSteamId)
                return GuestPresentationOutcome.LocalIsHost;
            if (senderSteamId == 0UL || senderSteamId == session.LocalSteamId)
                return GuestPresentationOutcome.SenderIsLocal;
            if (senderSteamId == session.HostSteamId)
                return GuestPresentationOutcome.SenderIsHost;

            if (!GuestPresentationFrame.TryDecode(body, out GuestPresentationFrame.Frame frame, out _))
                return GuestPresentationOutcome.MalformedFrame;

            // The body's origin is an assertion, not an authority token.
            if (frame.Origin != senderSteamId)
                return GuestPresentationOutcome.OriginMismatch;
            if (frame.SessionEpoch != session.Epoch)
                return GuestPresentationOutcome.WrongEpoch;
            if (!authority.IsAdmittedRemoteMember(senderSteamId))
                return GuestPresentationOutcome.NotAdmitted;
            if (!authority.IsCurrentRemoteNonce(senderSteamId, frame.TransportNonce))
                return GuestPresentationOutcome.StaleNonce;
            GuestPresentationOutcome floorOutcome = CheckFloor(frame);
            if (floorOutcome != GuestPresentationOutcome.Applied)
                return floorOutcome;

            if (!TryBuildPresentation(frame, out RemotePlayerParityPresentation presentation))
                return GuestPresentationOutcome.BadPresentation;

            // Capturing the exact avatar can call admission and native validation, so the session, the member and
            // the nonce are proved again before anything is committed.
            if (!manager.TryCaptureRemotePresentationTarget(
                    new CSteamID(senderSteamId), out RemotePlayerPresentationTarget target) || target == null)
                return GuestPresentationOutcome.NoTarget;
            if (!authority.IsSessionCurrent(session) ||
                !authority.TryGetSession(out GuestPresentationSession again) ||
                !ReferenceEquals(again.Token, session.Token) || again.Epoch != session.Epoch ||
                again.LocalIsHost || again.HostSteamId != session.HostSteamId ||
                !authority.IsAdmittedRemoteMember(senderSteamId) ||
                !authority.IsCurrentRemoteNonce(senderSteamId, frame.TransportNonce))
                return GuestPresentationOutcome.ContextChanged;
            floorOutcome = CheckFloor(frame);
            if (floorOutcome != GuestPresentationOutcome.Applied)
                return floorOutcome;

            // The floor moves before the avatar is touched, so a frame that fails to apply is still never replayed.
            floorByOrigin[frame.Origin] = new Floor { Nonce = frame.TransportNonce, Sequence = frame.Sequence };

            return RemotePlayerParityPresentationRouter.TryApply(manager, target, presentation, actionReceipts)
                ? GuestPresentationOutcome.Applied
                : GuestPresentationOutcome.ApplyRefused;
        }

        // Applied here means "admitted": the frame is above its origin's floor and the table has room.
        private GuestPresentationOutcome CheckFloor(GuestPresentationFrame.Frame frame)
        {
            if (floorByOrigin.TryGetValue(frame.Origin, out Floor floor))
            {
                // A different current nonce is a new incarnation of the sender: its order starts again.
                return floor.Nonce == frame.TransportNonce && frame.Sequence <= floor.Sequence
                    ? GuestPresentationOutcome.StaleSequence
                    : GuestPresentationOutcome.Applied;
            }

            return floorByOrigin.Count >= MaxFloors
                ? GuestPresentationOutcome.FloorFull
                : GuestPresentationOutcome.Applied;
        }

        /// <summary>
        /// The presentation the router takes. Only the area facts that the frame carries are filled in; every tool and
        /// attack fact takes its native default (nothing is using a tool and nothing is attacking), because this lane
        /// never carries an instruction to run either on the receiver.
        /// </summary>
        internal static bool TryBuildPresentation(
            GuestPresentationFrame.Frame frame, out RemotePlayerParityPresentation presentation)
        {
            presentation = null;
            if (frame == null || GuestPresentationFrame.Validate(frame) != GuestPresentationFrame.Fault.None)
                return false;
            if (!RemotePlayerRuntimeContext.TryCreate(
                    frame.ZoneId, frame.SubZoneId, frame.IsInDungeon, frame.DungeonLevel, frame.DungeonPresetName,
                    frame.ControlEnabled,
                    false, false, false, false, false, false, 0, -1f, -1, -1L, string.Empty, string.Empty,
                    Vector3.zero, false, -1, false, false, false, -1f,
                    out RemotePlayerRuntimeContext context))
                return false;
            return RemotePlayerParityPresentation.TryCreate(
                frame.Origin, frame.TransportNonce, frame.Sequence, BuildActionFingerprint(frame),
                frame.AnimState, frame.ItemType, frame.GlobalState,
                new Vector2(frame.DirectionX, frame.DirectionY), frame.HasOverhead, frame.OverheadItemJson,
                context, frame.PoseSequence, frame.OwnerKind, frame.ActionSequence, out presentation);
        }

        /// <summary>
        /// What makes two frames the same action for the router's receipt. It follows the host parity snapshot's rule
        /// (the direction counts only for an action that is not plain idling or walking), leaves the area facts out so
        /// that a changed area refreshes the passive context without replaying the action, and stands for the overhead
        /// item by its length and a hash so the fingerprint stays within the router's bound.
        /// </summary>
        internal static string BuildActionFingerprint(GuestPresentationFrame.Frame frame)
        {
            var builder = new StringBuilder(96);
            builder.Append("guest|").Append(frame.AnimState).Append('|').Append(frame.ItemType).Append('|')
                .Append(frame.GlobalState).Append('|');
            bool directionMatters = frame.AnimState != (int)CharAnimState.Idle &&
                frame.AnimState != (int)CharAnimState.Walking;
            directionMatters = directionMatters || frame.GlobalState < 0 || frame.GlobalState >= 100;
            if (directionMatters)
                builder.Append(frame.DirectionX).Append('|').Append(frame.DirectionY).Append('|');
            builder.Append(frame.HasOverhead).Append('|').Append(frame.OverheadItemJson.Length).Append('|')
                .Append(Hash(frame.OverheadItemJson).ToString("x16"));
            return builder.ToString();
        }

        private static ulong Hash(string text)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                for (int i = 0; i < text.Length; i++)
                {
                    hash ^= text[i];
                    hash *= 1099511628211UL;
                }

                return hash;
            }
        }
    }
}
