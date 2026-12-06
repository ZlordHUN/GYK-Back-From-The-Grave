using System;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded, immutable facts reported by one remote character. These values
    /// describe the sender's runtime state; they are not instructions to run the
    /// sender's tool, attack, or local-control state on this machine.
    /// </summary>
    internal sealed class RemotePlayerRuntimeContext
    {
        internal const int MaxZoneIdLength = 256;
        internal const int MaxSubZoneIdLength = 256;
        internal const int MaxDungeonPresetNameLength = 256;
        internal const int MaxTargetIdLength = 512;
        private const float MaxWorldCoordinate = 1000000f;
        private const int MaxRuntimeInteger = 1000000;

        internal string ZoneId { get; }
        internal string SubZoneId { get; }
        internal bool IsInDungeon { get; }
        internal int DungeonLevel { get; }
        internal string DungeonPresetName { get; }
        internal bool ControlEnabled { get; }
        internal bool ToolIsUsing { get; }
        internal bool ToolPlayingAnimation { get; }
        internal bool ToolDrivenByAnimEvent { get; }
        internal bool ToolTargetStateChanged { get; }
        internal bool ToolTriedToStop { get; }
        internal bool ToolWasUsing { get; }
        internal int ToolActionDelay { get; }
        internal float ToolActionElapsed { get; }
        internal int ToolCurrentType { get; }
        internal long ToolTargetUniqueId { get; }
        internal string ToolTargetObjId { get; }
        internal string ToolTargetCustomTag { get; }
        internal Vector3 ToolTargetPosition { get; }
        internal bool AttackPerforming { get; }
        internal int AttackType { get; }
        internal bool AttackAnimBasedTiming { get; }
        internal bool AttackUsingItem { get; }
        internal bool AttackSuccessed { get; }
        internal float AttackStoppedElapsed { get; }

        private RemotePlayerRuntimeContext(
            string zoneId,
            string subZoneId,
            bool isInDungeon,
            int dungeonLevel,
            string dungeonPresetName,
            bool controlEnabled,
            bool toolIsUsing,
            bool toolPlayingAnimation,
            bool toolDrivenByAnimEvent,
            bool toolTargetStateChanged,
            bool toolTriedToStop,
            bool toolWasUsing,
            int toolActionDelay,
            float toolActionElapsed,
            int toolCurrentType,
            long toolTargetUniqueId,
            string toolTargetObjId,
            string toolTargetCustomTag,
            Vector3 toolTargetPosition,
            bool attackPerforming,
            int attackType,
            bool attackAnimBasedTiming,
            bool attackUsingItem,
            bool attackSuccessed,
            float attackStoppedElapsed)
        {
            ZoneId = zoneId;
            SubZoneId = subZoneId;
            IsInDungeon = isInDungeon;
            DungeonLevel = dungeonLevel;
            DungeonPresetName = dungeonPresetName;
            ControlEnabled = controlEnabled;
            ToolIsUsing = toolIsUsing;
            ToolPlayingAnimation = toolPlayingAnimation;
            ToolDrivenByAnimEvent = toolDrivenByAnimEvent;
            ToolTargetStateChanged = toolTargetStateChanged;
            ToolTriedToStop = toolTriedToStop;
            ToolWasUsing = toolWasUsing;
            ToolActionDelay = toolActionDelay;
            ToolActionElapsed = toolActionElapsed;
            ToolCurrentType = toolCurrentType;
            ToolTargetUniqueId = toolTargetUniqueId;
            ToolTargetObjId = toolTargetObjId;
            ToolTargetCustomTag = toolTargetCustomTag;
            ToolTargetPosition = toolTargetPosition;
            AttackPerforming = attackPerforming;
            AttackType = attackType;
            AttackAnimBasedTiming = attackAnimBasedTiming;
            AttackUsingItem = attackUsingItem;
            AttackSuccessed = attackSuccessed;
            AttackStoppedElapsed = attackStoppedElapsed;
        }

        internal static bool TryCreate(
            string zoneId,
            string subZoneId,
            bool isInDungeon,
            int dungeonLevel,
            string dungeonPresetName,
            bool controlEnabled,
            bool toolIsUsing,
            bool toolPlayingAnimation,
            bool toolDrivenByAnimEvent,
            bool toolTargetStateChanged,
            bool toolTriedToStop,
            bool toolWasUsing,
            int toolActionDelay,
            float toolActionElapsed,
            int toolCurrentType,
            long toolTargetUniqueId,
            string toolTargetObjId,
            string toolTargetCustomTag,
            Vector3 toolTargetPosition,
            bool attackPerforming,
            int attackType,
            bool attackAnimBasedTiming,
            bool attackUsingItem,
            bool attackSuccessed,
            float attackStoppedElapsed,
            out RemotePlayerRuntimeContext context)
        {
            context = null;
            zoneId = zoneId ?? string.Empty;
            subZoneId = subZoneId ?? string.Empty;
            dungeonPresetName = dungeonPresetName ?? string.Empty;
            toolTargetObjId = toolTargetObjId ?? string.Empty;
            toolTargetCustomTag = toolTargetCustomTag ?? string.Empty;

            if (zoneId.Length > MaxZoneIdLength ||
                subZoneId.Length > MaxSubZoneIdLength ||
                dungeonPresetName.Length > MaxDungeonPresetNameLength ||
                toolTargetObjId.Length > MaxTargetIdLength ||
                toolTargetCustomTag.Length > MaxTargetIdLength ||
                dungeonLevel < -1 || dungeonLevel > MaxRuntimeInteger ||
                toolActionDelay < -1 || toolActionDelay > MaxRuntimeInteger ||
                toolCurrentType < -1 || toolCurrentType > MaxRuntimeInteger ||
                toolTargetUniqueId < -1L ||
                attackType < -1 || attackType > MaxRuntimeInteger ||
                !IsElapsed(toolActionElapsed) ||
                !IsElapsed(attackStoppedElapsed) ||
                !IsBoundedCoordinate(toolTargetPosition.x) ||
                !IsBoundedCoordinate(toolTargetPosition.y) ||
                !IsBoundedCoordinate(toolTargetPosition.z))
            {
                return false;
            }

            context = new RemotePlayerRuntimeContext(
                zoneId,
                subZoneId,
                isInDungeon,
                dungeonLevel,
                dungeonPresetName,
                controlEnabled,
                toolIsUsing,
                toolPlayingAnimation,
                toolDrivenByAnimEvent,
                toolTargetStateChanged,
                toolTriedToStop,
                toolWasUsing,
                toolActionDelay,
                toolActionElapsed,
                toolCurrentType,
                toolTargetUniqueId,
                toolTargetObjId,
                toolTargetCustomTag,
                toolTargetPosition,
                attackPerforming,
                attackType,
                attackAnimBasedTiming,
                attackUsingItem,
                attackSuccessed,
                attackStoppedElapsed);
            return true;
        }

        private static bool IsElapsed(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                (value == -1f || value >= 0f);
        }

        private static bool IsBoundedCoordinate(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= -MaxWorldCoordinate && value <= MaxWorldCoordinate;
        }
    }
}
