using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's hold of a porter station's worker take (PorterStationGUI.TakeWorker; notes FU; decision 111). On a guest's
    /// game the whole native method is held: the worker's removal to stock is shared and the host decides it, and the
    /// overhead item is the requester's own. The request goes to the host as worker.zombie:v1 PorterTake, the window closes
    /// as the native method would, and the requester applies its own part (the take grant) only after the host grants it.
    /// The host's own call stays native.
    /// </summary>
    internal static class ZombieWorkerPorterTakeHold
    {
        private static readonly FieldInfo StationField = typeof(PorterStationGUI).GetField(
            "_wgo", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>True when the native TakeWorker is held and must be skipped. False leaves the native method to run.</summary>
        internal static bool TryHold(PorterStationGUI gui)
        {
            if (gui == null || !ZombieWorkerLinkTakeHoldPolicy.ShouldHold(SceneWriteLive.IsGuestRun(), ObserverReplayMarks.ReplayCausedNow()))
                return false;

            // Held from here on: a failure below must never let the native method run as well.
            try
            {
                WorldGameObject station = StationField == null ? null : StationField.GetValue(gui) as WorldGameObject;
                SendTake(gui, station);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] Porter take was held and not sent: " + ex.GetType().Name);
            }

            return true;
        }

        /// <summary>Begins the host-local native take before its overhead writes and retains the lease through the full body.</summary>
        internal static bool TryBeginNativeTake(PorterStationGUI gui,
            out ZombieWorkerRemovalHold.NativeStockMutationCall call)
        {
            call = null;
            WorldGameObject station = gui == null || StationField == null
                ? null
                : StationField.GetValue(gui) as WorldGameObject;
            WorldGameObject worker = station == null ? null : station.linked_worker;
            if (station == null || worker == null)
                return true;
            return ZombieWorkerRemovalHold.TryBeginNativeStockTake(station, worker,
                ZombieWorkerWire.PorterTakeOperation, out call);
        }

        private static void SendTake(PorterStationGUI gui, WorldGameObject station)
        {
            // The native method does nothing when the station has no worker: it logs and returns, so nothing is sent.
            if (station == null || !station.has_linked_worker || station.linked_worker == null)
                return;

            Worker worker = station.linked_worker.worker;
            long workerId = worker == null ? 0L : worker.worker_unique_id;
            if (!ZombieWorkerLinkTakeHoldPolicy.RequestIsSendable(station.unique_id, workerId))
                return;

            ulong nonce = ZombieWorkerSend.NewNonce();
            if (!ZombieWorkerSend.TrySendLinkOrTake(ZombieWorkerWire.PorterTakeOperation, station.unique_id, workerId, nonce,
                    code => OnAnswer(workerId, code), out string reason))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] Porter take of worker " + workerId + " was not sent: " + reason);
            }

            // The native method closes the window at its end; the held one closes it when the request is out.
            gui.OnClosePressed();
        }

        /// <summary>The requester's part. Runs once, when the host has answered.</summary>
        private static void OnAnswer(long workerId, byte code)
        {
            if (!ZombieWorkerRequesterPolicy.GrantApplies(code))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The host did not grant the porter take of worker " + workerId + ": code " + code);
                return;
            }

            try
            {
                ZombieWorkerLinkTakeHold.ApplyTakeGrant(workerId);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The granted porter take was not applied on this game: " + ex.GetType().Name);
            }
        }
    }
}
