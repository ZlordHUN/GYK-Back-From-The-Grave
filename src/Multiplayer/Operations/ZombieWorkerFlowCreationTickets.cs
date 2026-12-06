using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Associates an asynchronous worker-creation graph with the exact worker emitted by its spawn node. Script and worker
    /// values are opaque here so the identity rules can be tested without Unity or the game assemblies.
    /// </summary>
    internal sealed class ZombieWorkerFlowCreationTickets
    {
        internal sealed class Ticket
        {
            internal object Script;
            internal Action<ZombieWorkerCreated> OnCreated;
            internal object Worker;
            internal bool HasWorker;
            internal int ActiveNodeFrames;
            internal bool FinishRequested;
            internal bool Aborted;
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }

        private readonly Dictionary<object, Ticket> tickets = new Dictionary<object, Ticket>(new ReferenceComparer());
        private readonly int maximumTickets;

        internal ZombieWorkerFlowCreationTickets(int maximumTickets = 512)
        {
            this.maximumTickets = maximumTickets > 0 ? maximumTickets : 1;
        }

        internal int Count => tickets.Count;

        internal bool Register(object script, Action<ZombieWorkerCreated> onCreated, out Ticket ticket)
        {
            ticket = null;
            if (script == null || onCreated == null || tickets.ContainsKey(script) || tickets.Count >= maximumTickets)
                return false;

            ticket = new Ticket { Script = script, OnCreated = onCreated };
            tickets.Add(script, ticket);
            return true;
        }

        internal bool TryBeginNode(object script, out Ticket ticket)
        {
            ticket = null;
            if (script == null || !tickets.TryGetValue(script, out ticket) || ticket.FinishRequested || ticket.Aborted)
            {
                ticket = null;
                return false;
            }
            ticket.ActiveNodeFrames++;
            return true;
        }

        /// <summary>Captures the first worker from this script's exact spawn node; a later flow cannot overwrite it.</summary>
        internal bool TryCaptureWorker(Ticket ticket, object script, object worker)
        {
            if (ticket == null || script == null || worker == null || !ReferenceEquals(ticket.Script, script) ||
                ticket.HasWorker || ticket.Aborted || !tickets.TryGetValue(script, out Ticket current) || !ReferenceEquals(current, ticket))
                return false;

            ticket.Worker = worker;
            ticket.HasWorker = true;
            return true;
        }

        /// <summary>
        /// Ends one exact attached script and returns its captured worker once. A no-output/failed graph returns false;
        /// a duplicate termination cannot deliver the same worker again.
        /// </summary>
        internal bool TryFinish(object script, out Action<ZombieWorkerCreated> onCreated, out object worker, out bool ready)
        {
            onCreated = null;
            worker = null;
            ready = false;
            if (script == null || !tickets.TryGetValue(script, out Ticket ticket) || ticket.Aborted || ticket.FinishRequested)
                return false;

            ticket.FinishRequested = true;
            if (ticket.ActiveNodeFrames > 0)
                return true;

            tickets.Remove(script);
            ready = true;
            onCreated = ticket.OnCreated;
            if (ticket.HasWorker)
                worker = ticket.Worker;
            return true;
        }

        /// <summary>Leaves one exact node frame and finalizes a deferred finish once its out_wgo has been checked.</summary>
        internal bool TryEndNode(Ticket ticket, object script,
            out Action<ZombieWorkerCreated> onCreated, out object worker)
        {
            onCreated = null;
            worker = null;
            if (ticket == null || script == null || !ReferenceEquals(ticket.Script, script) ||
                !tickets.TryGetValue(script, out Ticket current) || !ReferenceEquals(current, ticket) ||
                ticket.ActiveNodeFrames <= 0)
                return false;

            ticket.ActiveNodeFrames--;
            if (ticket.ActiveNodeFrames != 0 || (!ticket.FinishRequested && !ticket.Aborted))
                return false;

            tickets.Remove(script);
            if (!ticket.Aborted && ticket.FinishRequested)
            {
                onCreated = ticket.OnCreated;
                if (ticket.HasWorker)
                    worker = ticket.Worker;
            }
            return true;
        }

        internal bool EndWithoutDelivery(object script)
        {
            if (script == null || !tickets.TryGetValue(script, out Ticket ticket) || ticket.FinishRequested || ticket.Aborted)
                return false;
            ticket.Aborted = true;
            if (ticket.ActiveNodeFrames == 0)
                tickets.Remove(script);
            return true;
        }
    }
}
