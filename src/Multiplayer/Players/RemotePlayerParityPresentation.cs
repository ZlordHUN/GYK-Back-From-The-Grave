using System;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable, already-decoded presentation values for one accepted parity
    /// snapshot. Runtime facts stay passive; the action tuple feeds the existing
    /// animation/fishing/formation presentation path.
    /// </summary>
    internal sealed class RemotePlayerParityPresentation
    {
        internal ulong OriginSteamId { get; }
        internal ulong TransportSessionNonce { get; }
        internal ulong Sequence { get; }
        internal string ActionFingerprint { get; }
        internal int AnimState { get; }
        internal int ItemType { get; }
        internal int GlobalState { get; }
        internal Vector2 Direction { get; }
        internal bool HasOverhead { get; }
        internal string OverheadItemJson { get; }
        internal RemotePlayerRuntimeContext RuntimeContext { get; }
        // The pose stamp fields of the snapshot. The decoder has already refused
        // a zero pose counter and an owner kind other than generic.
        internal uint PoseSequence { get; }
        internal byte OwnerKind { get; }
        internal uint ActionSequence { get; }

        private RemotePlayerParityPresentation(
            ulong originSteamId,
            ulong transportSessionNonce,
            ulong sequence,
            string actionFingerprint,
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson,
            RemotePlayerRuntimeContext runtimeContext,
            uint poseSequence,
            byte ownerKind,
            uint actionSequence)
        {
            OriginSteamId = originSteamId;
            TransportSessionNonce = transportSessionNonce;
            Sequence = sequence;
            ActionFingerprint = actionFingerprint;
            AnimState = animState;
            ItemType = itemType;
            GlobalState = globalState;
            Direction = direction;
            HasOverhead = hasOverhead;
            OverheadItemJson = overheadItemJson;
            RuntimeContext = runtimeContext;
            PoseSequence = poseSequence;
            OwnerKind = ownerKind;
            ActionSequence = actionSequence;
        }

        internal static bool TryCreate(
            ulong originSteamId,
            ulong transportSessionNonce,
            ulong sequence,
            string actionFingerprint,
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson,
            RemotePlayerRuntimeContext runtimeContext,
            uint poseSequence,
            byte ownerKind,
            uint actionSequence,
            out RemotePlayerParityPresentation presentation)
        {
            presentation = null;
            overheadItemJson = overheadItemJson ?? string.Empty;
            if (originSteamId == 0UL || transportSessionNonce == 0UL ||
                sequence == 0UL || string.IsNullOrEmpty(actionFingerprint) ||
                actionFingerprint.Length > 65536 || runtimeContext == null ||
                overheadItemJson.Length > 65536 ||
                !IsBoundedCoordinate(direction.x) ||
                !IsBoundedCoordinate(direction.y))
            {
                return false;
            }

            presentation = new RemotePlayerParityPresentation(
                originSteamId,
                transportSessionNonce,
                sequence,
                actionFingerprint,
                animState,
                itemType,
                globalState,
                direction,
                hasOverhead,
                overheadItemJson,
                runtimeContext,
                poseSequence,
                ownerKind,
                actionSequence);
            return true;
        }

        private static bool IsBoundedCoordinate(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= -1000000f && value <= 1000000f;
        }
    }
}
