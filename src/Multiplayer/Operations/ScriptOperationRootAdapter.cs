using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Opens script roots and nested children on a <see cref="ScriptOperationLedger"/>
    /// from values the caller already holds, so no caller supplies an actor,
    /// epoch or generation as a number. A root takes the authorized operation
    /// context and the current authority snapshot; a child takes the scope of
    /// the script that runs it and the catalog row of the node that starts it.
    /// Nothing calls this file yet. It is unwired, like the ledger.
    /// </summary>
    internal static class ScriptOperationRootAdapter
    {
        /// <summary>
        /// The shipped script entry rows that carry an initiator: the entries a
        /// future host route would mark host-decided. This is a read-only list
        /// of candidates. No shipped row is host-decided, so
        /// <see cref="TryOpenHostDecidedRoot"/> refuses every one of them.
        /// </summary>
        internal static readonly IReadOnlyList<ScriptEntryRow> InitiatorCandidates = Array.AsReadOnly(CandidateRows());

        /// <summary>
        /// Opens the root of a host-decided script entry. The row must be
        /// host-decided and must carry the initiator; any other row is refused
        /// with <see cref="ScriptLineageFailure.InvalidKind"/> and nothing
        /// changes. The entry kind is the row's kind. The admission generation
        /// is read from the snapshot for the initiator the authorized context
        /// names, and the world generation comes from the same snapshot. A
        /// context from a session epoch other than the snapshot's is refused,
        /// so a context that was authorized earlier cannot start a script in a
        /// later session.
        /// </summary>
        internal static bool TryOpenHostDecidedRoot(
            ScriptOperationLedger ledger,
            ActorOperationContext authorizedRoot,
            ScriptAuthoritySnapshot authority,
            ScriptEntryRow row,
            string scriptName,
            out ScriptOperationScope scope,
            out ScriptLineageFailure failure)
        {
            scope = null;
            if (ledger == null || authorizedRoot == null)
            {
                failure = ScriptLineageFailure.MissingRootContext;
                return false;
            }
            if (!ScriptEntryCoverage.IsHostDecision(row.Handling) || !ScriptEntryCoverage.CarriesInitiator(row.Initiator))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            ScriptEntryKind entryKind = row.Kind;
            if (entryKind == ScriptEntryKind.None || !Enum.IsDefined(typeof(ScriptEntryKind), entryKind))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            if (authority.SessionEpoch == 0UL || authority.SessionEpoch != authorizedRoot.SessionEpoch)
            {
                failure = ScriptLineageFailure.EpochChanged;
                return false;
            }
            ulong admission = authority.GetAdmissionGeneration(authorizedRoot.AuthenticatedActorSteamId);
            if (admission == 0UL)
            {
                failure = ScriptLineageFailure.ActorReleased;
                return false;
            }
            return ledger.TryOpenRoot(authorizedRoot, admission, authority.WorldGeneration,
                (byte)entryKind, scriptName, out scope, out failure);
        }

        private static ScriptEntryRow[] CandidateRows()
        {
            var candidates = new List<ScriptEntryRow>();
            foreach (ScriptEntryRow row in ScriptEntryCoverage.Rows)
            {
                if (ScriptEntryCoverage.CarriesInitiator(row.Initiator))
                    candidates.Add(row);
            }
            return candidates.ToArray();
        }

        /// <summary>
        /// The continuation kind a catalog row opens a child with. Only a node
        /// that runs a script on the same call stack opens a child. A node that
        /// fires a world-object or global event leaves the stack and needs a
        /// token, not a child. A row that claims both forms is refused.
        /// </summary>
        internal static ScriptContinuationKind ChildKindOf(ScriptContinuation continuation)
        {
            bool nested = (continuation & ScriptContinuation.NestedScript) != 0;
            bool attached = (continuation & ScriptContinuation.AttachedScript) != 0;
            if (nested == attached)
                return ScriptContinuationKind.None;
            return nested ? ScriptContinuationKind.NestedRun : ScriptContinuationKind.AttachedRun;
        }

        /// <summary>
        /// Opens a script started by a running one, under that script's scope. The
        /// node must be a catalog row that starts a script; the child inherits the
        /// initiator from the scope and nothing else is taken from the caller.
        /// </summary>
        internal static bool TryOpenNestedScript(
            ScriptOperationLedger ledger,
            ScriptOperationScope current,
            ScriptFlowNodeRule node,
            string scriptName,
            out ScriptOperationScope child,
            out ScriptLineageFailure failure)
        {
            child = null;
            if (ledger == null || current == null)
            {
                failure = ScriptLineageFailure.UnknownScope;
                return false;
            }
            if (node == null || node.Rule == null)
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            ScriptContinuationKind kind = ChildKindOf(node.Rule.Continuation);
            if (kind == ScriptContinuationKind.None)
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            return ledger.TryOpenChild(current, kind, scriptName, out child, out failure);
        }
    }
}
