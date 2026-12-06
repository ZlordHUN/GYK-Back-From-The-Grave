using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's hold of a zombie worker's link and take (notes FI, FL, FQ; decision 111). On a guest's game, outside an
    /// observer replay, the four native expression bodies do not run. The body sends worker.zombie:v1 Link or Take to the
    /// host, and returns false, the value the native body returns when it does nothing. The host decides and runs the
    /// shared steps once. The requester applies only its own overhead slot after the host grants the request. A host, a
    /// no-session call and a replayed node keep the native body.
    /// </summary>
    internal static class ZombieWorkerLinkTakeHold
    {
        private const string WorkingZombiePrefix = "working_zombie_pseudoitem";

        private static readonly FieldInfo TargetField = typeof(SmartExpression).GetField(
            "_wgo", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// True when the native body is held and must be skipped. <paramref name="result"/> is the value the body returns
        /// instead. False leaves the native body to run.
        /// </summary>
        internal static bool TryHold(SmartExpression expression, ZombieWorkerHeldKind kind, out bool result)
        {
            result = false;
            if (expression == null || (kind != ZombieWorkerHeldKind.Link && kind != ZombieWorkerHeldKind.Take))
                return false;
            if (!ZombieWorkerLinkTakeHoldPolicy.ShouldHold(SceneWriteLive.IsGuestRun(), ObserverReplayMarks.ReplayCausedNow()))
                return false;

            // Held from here on: a failure below must never let the native body run as well.
            try
            {
                WorldGameObject target = TargetField == null ? null : TargetField.GetValue(expression) as WorldGameObject;
                if (kind == ZombieWorkerHeldKind.Link)
                    SendLink(target);
                else
                    SendTake(target);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] Link or take was held and not sent: " + ex.GetType().Name);
            }

            return true;
        }

        /// <summary>
        /// Begins the host's whole native take body before it can change overhead. The shared stock call inside that body is
        /// routed through a one-use permit; this lease remains held until the body finishes its personal overhead updates.
        /// Empty native takes remain ordinary no-ops.
        /// </summary>
        internal static bool TryBeginNativeTake(SmartExpression expression,
            out ZombieWorkerRemovalHold.NativeStockMutationCall call)
        {
            call = null;
            WorldGameObject target = expression == null || TargetField == null
                ? null
                : TargetField.GetValue(expression) as WorldGameObject;
            WorldGameObject worker = target == null ? null : target.linked_worker;
            if (target == null || worker == null)
                return true;
            return ZombieWorkerRemovalHold.TryBeginNativeStockTake(target, worker,
                ZombieWorkerWire.TakeOperation, out call);
        }

        /// <summary>The worker registry entry on this copy, or null. The worker's item and stock object come from it.</summary>
        internal static Worker RegistryWorker(long workerUniqueId)
        {
            if (MainGame.me == null || MainGame.me.save == null || workerUniqueId <= 0L)
                return null;
            return MainGame.me.save.workers.GetWorker(workerUniqueId);
        }

        /// <summary>True when an overhead item is a working zombie's worker item.</summary>
        internal static bool IsWorkingZombieItem(Item item)
        {
            return item != null && !item.IsEmpty() && item.id != null && item.id.StartsWith(WorkingZombiePrefix, StringComparison.Ordinal);
        }

        private static void SendLink(WorldGameObject target)
        {
            // The link's worker is the one in the requester's overhead slot, as the native body reads it.
            Item overhead = MainGame.me.player.components.character.GetOverheadItem();
            if (!IsWorkingZombieItem(overhead) || target == null)
                return;

            long workerId = overhead.worker == null ? 0L : overhead.worker.worker_unique_id;
            if (!ZombieWorkerLinkTakeHoldPolicy.RequestIsSendable(target.unique_id, workerId))
                return;
            Send(ZombieWorkerWire.LinkOperation, target, workerId, ZombieWorkerHeldKind.Link);
        }

        private static void SendTake(WorldGameObject target)
        {
            // The take's worker is the target's linked worker, as the native body reads it.
            if (target == null || !target.has_linked_worker || target.components == null || target.components.craft == null ||
                !target.components.craft.is_crafting)
                return;

            WorldGameObject linked = target.linked_worker;
            Worker worker = linked == null ? null : linked.worker;
            long workerId = worker == null ? 0L : worker.worker_unique_id;
            if (!ZombieWorkerLinkTakeHoldPolicy.RequestIsSendable(target.unique_id, workerId))
                return;
            Send(ZombieWorkerWire.TakeOperation, target, workerId, ZombieWorkerHeldKind.Take);
        }

        private static void Send(byte operation, WorldGameObject target, long workerId, ZombieWorkerHeldKind kind)
        {
            ulong nonce = ZombieWorkerSend.NewNonce();
            long targetId = target.unique_id;
            if (!ZombieWorkerSend.TrySendLinkOrTake(operation, targetId, workerId, nonce,
                    code => OnAnswer(kind, workerId, code), out string reason))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] " + kind + " of worker " + workerId + " was not sent: " + reason);
            }
        }

        /// <summary>The requester's part. Runs once, when the host has answered.</summary>
        private static void OnAnswer(ZombieWorkerHeldKind kind, long workerId, byte code)
        {
            if (!ZombieWorkerRequesterPolicy.GrantApplies(code))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The host did not grant the " + kind + " of worker " + workerId + ": code " + code);
                return;
            }

            try
            {
                if (kind == ZombieWorkerHeldKind.Link)
                    ApplyLinkGrant(workerId);
                else
                    ApplyTakeGrant(workerId);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The granted " + kind + " was not applied on this game: " + ex.GetType().Name);
            }
        }

        /// <summary>A granted link clears the requester's overhead worker item, as the native body does on success.</summary>
        private static void ApplyLinkGrant(long workerId)
        {
            BaseCharacterComponent character = MainGame.me.player.components.character;
            Item overhead = character.GetOverheadItem();
            bool working = IsWorkingZombieItem(overhead);
            long held = working && overhead.worker != null ? overhead.worker.worker_unique_id : 0L;
            if (ZombieWorkerRequesterPolicy.LinkClearsOverhead(working, held, workerId))
                character.SetOverheadItem(null);
        }

        /// <summary>
        /// A granted take drops the requester's previous overhead item through the drop lane, then takes the worker's item.
        /// The host has already moved the worker to stock; the requester builds the item from its own registry entry.
        /// </summary>
        internal static void ApplyTakeGrant(long workerId)
        {
            Worker worker = RegistryWorker(workerId);
            Item item = worker == null ? null : worker.GetOverheadItem();
            if (!ZombieWorkerRequesterPolicy.TakeBuildsOverhead(workerId, item != null))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The granted take of worker " + workerId + " has no item on this game.");
                return;
            }

            BaseCharacterComponent character = MainGame.me.player_char;
            if (character.has_overhead)
            {
                Item previous = character.GetOverheadItem();
                MainGame.me.player.DropItem(previous, Direction.None, default(Vector3), 1f, true);
                character.SetOverheadItem(null);
            }

            character.SetOverheadItem(item);
        }
    }
}
