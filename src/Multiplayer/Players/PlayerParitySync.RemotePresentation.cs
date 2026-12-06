using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class PlayerParitySync
    {
        /// <summary>
        /// Routes an already-authenticated parity snapshot through the exact
        /// avatar captured at receiver entry. The caller invokes this only
        /// after the independent campaign receipt has committed.
        /// </summary>
        internal bool TryApplyRemoteParitySnapshot(
            OnlineCoopManager onlineCoop,
            RemotePlayerPresentationTarget target,
            PlayerParitySnapshot snapshot,
            IDictionary<ulong, RemotePlayerParityActionReceipt> actionReceipts)
        {
            if (onlineCoop == null || target == null || snapshot == null ||
                actionReceipts == null ||
                snapshot.Version < PayloadVersion ||
                snapshot.OriginSteamId == 0UL ||
                snapshot.OriginSteamId != target.Actor.m_SteamID)
            {
                return false;
            }

            if (!RemotePlayerRuntimeContext.TryCreate(
                    snapshot.ZoneId,
                    snapshot.SubZoneId,
                    snapshot.IsInDungeon,
                    snapshot.DungeonLevel,
                    snapshot.DungeonPresetName,
                    snapshot.ControlEnabled,
                    snapshot.ToolIsUsing,
                    snapshot.ToolPlayingAnimation,
                    snapshot.ToolDrivenByAnimEvent,
                    snapshot.ToolTargetStateChanged,
                    snapshot.ToolTriedToStop,
                    snapshot.ToolWasUsing,
                    snapshot.ToolActionDelay,
                    snapshot.ToolActionElapsed,
                    snapshot.ToolCurrentType,
                    snapshot.ToolTargetUniqueId,
                    snapshot.ToolTargetObjId,
                    snapshot.ToolTargetCustomTag,
                    snapshot.ToolTargetPosition,
                    snapshot.AttackPerforming,
                    snapshot.AttackType,
                    snapshot.AttackAnimBasedTiming,
                    snapshot.AttackUsingItem,
                    snapshot.AttackSuccessed,
                    snapshot.AttackStoppedElapsed,
                    out RemotePlayerRuntimeContext runtimeContext))
            {
                throw new InvalidDataException(
                    "Remote runtime context contains an out-of-bounds value");
            }

            if (!RemotePlayerParityPresentation.TryCreate(
                    snapshot.OriginSteamId,
                    snapshot.TransportSessionNonce,
                    snapshot.Sequence,
                    snapshot.ActionFingerprint,
                    snapshot.AnimState,
                    snapshot.ItemType,
                    snapshot.GlobalState,
                    snapshot.Direction,
                    snapshot.HasOverhead,
                    snapshot.OverheadItemJson,
                    runtimeContext,
                    snapshot.PoseSequence,
                    snapshot.OwnerKind,
                    snapshot.ActionSequence,
                    out RemotePlayerParityPresentation presentation))
            {
                throw new InvalidDataException(
                    "Remote parity presentation contains an invalid envelope");
            }

            return RemotePlayerParityPresentationRouter.TryApply(
                onlineCoop,
                target,
                presentation,
                actionReceipts);
        }
    }
}
