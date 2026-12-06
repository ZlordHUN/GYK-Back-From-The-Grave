using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed class RemotePlayerParityActionReceipt
    {
        internal readonly object RecordIdentity;
        internal readonly ulong TransportSessionNonce;
        internal readonly string ActionFingerprint;
        internal readonly PlayerComponent Player;
        internal readonly WorldGameObject WorldObject;
        internal readonly object ComponentsIdentity;
        internal readonly BaseCharacterComponent Character;
        internal readonly object ToolIdentity;
        internal readonly object AttackIdentity;

        internal RemotePlayerParityActionReceipt(
            RemotePlayerPresentationTarget target,
            ulong transportSessionNonce,
            string actionFingerprint)
        {
            RecordIdentity = target.RecordIdentity;
            TransportSessionNonce = transportSessionNonce;
            ActionFingerprint = actionFingerprint;
            Player = target.Player;
            WorldObject = target.WorldObject;
            ComponentsIdentity = target.ComponentsIdentity;
            Character = target.Character;
            ToolIdentity = target.ToolIdentity;
            AttackIdentity = target.AttackIdentity;
        }

        internal bool Matches(
            RemotePlayerPresentationTarget target,
            ulong transportSessionNonce,
            string actionFingerprint)
        {
            return target != null &&
                ReferenceEquals(RecordIdentity, target.RecordIdentity) &&
                TransportSessionNonce == transportSessionNonce &&
                ActionFingerprint == actionFingerprint &&
                ReferenceEquals(Player, target.Player) &&
                ReferenceEquals(WorldObject, target.WorldObject) &&
                ReferenceEquals(ComponentsIdentity, target.ComponentsIdentity) &&
                ReferenceEquals(Character, target.Character) &&
                ReferenceEquals(ToolIdentity, target.ToolIdentity) &&
                ReferenceEquals(AttackIdentity, target.AttackIdentity);
        }
    }

    /// <summary>
    /// Connects an admitted parity snapshot to one previously captured remote
    /// avatar. The action fingerprint advances only after the exact record has
    /// accepted both its visual action and passive runtime context.
    /// </summary>
    internal static class RemotePlayerParityPresentationRouter
    {
        internal static bool TryApply(
            OnlineCoopManager manager,
            RemotePlayerPresentationTarget target,
            RemotePlayerParityPresentation presentation,
            IDictionary<ulong, RemotePlayerParityActionReceipt>
                lastAppliedActionReceiptByOrigin)
        {
            if (manager == null || target == null || presentation == null ||
                lastAppliedActionReceiptByOrigin == null)
            {
                return false;
            }

            bool applyAction = true;
            if (lastAppliedActionReceiptByOrigin.TryGetValue(
                    presentation.OriginSteamId,
                    out RemotePlayerParityActionReceipt receipt) &&
                receipt.Matches(
                    target,
                    presentation.TransportSessionNonce,
                    presentation.ActionFingerprint))
            {
                applyAction = false;
            }

            if (!manager.ApplyRemoteSnapshotPresentation(
                    target, presentation, applyAction))
            {
                return false;
            }

            if (applyAction)
            {
                lastAppliedActionReceiptByOrigin[
                    presentation.OriginSteamId] =
                    new RemotePlayerParityActionReceipt(
                        target,
                        presentation.TransportSessionNonce,
                        presentation.ActionFingerprint);
            }

            return true;
        }
    }
}
