using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Pinned authority identities for the autopsy cleanup walk. Its passive
    /// admission proof is supplied by the game-facing adapter so this boundary
    /// remains package-free and directly testable.
    /// </summary>
    internal sealed class AutopsyBodyHandoffActorFence
    {
        private readonly object onlineRuntime;
        private readonly object transport;
        private readonly object session;
        private readonly object player;
        private readonly object registeredPlayer;
        private readonly object character;
        private readonly object actorHandle;
        private readonly bool hostAtCapture;

        internal AutopsyBodyHandoffActorFence(object onlineRuntime,
            object transport, object session, object player,
            object registeredPlayer, object character, object actorHandle,
            bool hostAtCapture)
        {
            this.onlineRuntime = onlineRuntime;
            this.transport = transport;
            this.session = session;
            this.player = player;
            this.registeredPlayer = registeredPlayer;
            this.character = character;
            this.actorHandle = actorHandle;
            this.hostAtCapture = hostAtCapture;
        }

        internal bool IsCurrent(object currentOnlineRuntime,
            bool onlineEnabled, bool isHost, object currentTransport, object currentSession,
            object currentPlayer, object currentRegisteredPlayer,
            object currentCharacter, object currentActorHandle,
            bool actorContinuationCurrent)
        {
            return onlineRuntime != null && transport != null && session != null &&
                player != null && registeredPlayer != null && character != null &&
                actorHandle != null && ReferenceEquals(onlineRuntime, currentOnlineRuntime) &&
                onlineEnabled && hostAtCapture == isHost &&
                ReferenceEquals(transport, currentTransport) &&
                ReferenceEquals(session, currentSession) &&
                ReferenceEquals(player, currentPlayer) &&
                ReferenceEquals(player, registeredPlayer) &&
                ReferenceEquals(registeredPlayer, currentRegisteredPlayer) &&
                ReferenceEquals(character, currentCharacter) &&
                ReferenceEquals(actorHandle, currentActorHandle) &&
                actorContinuationCurrent;
        }
    }

    /// <summary>
    /// The decisions behind the autopsy-table body handoff cleanup. The native
    /// handoff takes one body off the table and into the local player's hands;
    /// a synced inventory snapshot may leave an exact copy of that body behind
    /// as a different object. Only such a copy may be removed, only by the game
    /// that really made the handoff, and a body that is not provably a copy is
    /// never deleted. No Unity call is made here: the caller supplies the
    /// serializer and the liveness check, so every branch is testable.
    /// </summary>
    internal static class AutopsyBodyHandoffCleanup
    {
        /// <summary>The log budget of one session; a body-heavy run cannot flood the log.</summary>
        internal const int MaxLogLinesPerSession = 32;

        /// <summary>
        /// The one table that holds a single body (the game accepts a Body there
        /// only when it holds none). Two bodies of one definition serialize
        /// identically, so a copy can be told from a real second body only here.
        /// </summary>
        internal const string SingleBodyTableId = "autopsi_table";

        /// <summary>What a handoff's source table allows the cleanup to do.</summary>
        internal enum TableKind
        {
            /// <summary>Not an autopsy table (morgue, resurrection, soul extractor): not this cleanup's business.</summary>
            NotAutopsyTable,
            /// <summary>Passes the game's autopsy flag but may hold several real bodies: every body stays.</summary>
            SharedTable,
            /// <summary>The single-body autopsy table: a replica may be removed.</summary>
            SingleBodyTable
        }

        private static readonly object LogLock = new object();
        private static object logSession;
        private static int logLines;
        private static int keptDistinctTotal;
        private static int refusedTotal;
        private static int sharedTableTotal;

        /// <summary>Distinct leftover bodies that were kept on a table, over the process lifetime.</summary>
        internal static int KeptDistinctTotal => keptDistinctTotal;

        /// <summary>Handoffs whose cleanup was refused for a failed actor or table check.</summary>
        internal static int RefusedTotal => refusedTotal;

        /// <summary>Handoffs from a flagged table that may hold several bodies; expected, never logged.</summary>
        internal static int SharedTableTotal => sharedTableTotal;

        /// <summary>
        /// Classifies the table a body was taken from by the game's autopsy flag
        /// and its object id. Only the single-body table may be cleaned.
        /// </summary>
        internal static TableKind Classify(bool autopsyFlag, string objId)
        {
            if (!autopsyFlag) return TableKind.NotAutopsyTable;
            return string.Equals(objId, SingleBodyTableId, StringComparison.Ordinal)
                ? TableKind.SingleBodyTable
                : TableKind.SharedTable;
        }

        /// <summary>
        /// Cleanup may run only for an online game whose bound session names the
        /// local player as the actor, only when the native call has just put the
        /// item in that player's hands, and only for a table that is still live.
        /// </summary>
        internal static bool MayClean(
            bool online,
            bool sessionBound,
            bool actorMatches,
            bool itemInHands,
            bool tableLive)
        {
            return Refusal(online, sessionBound, actorMatches, itemInHands, tableLive) == null;
        }

        /// <summary>The first failed condition as a log reason, or null when cleanup may run.</summary>
        internal static string Refusal(
            bool online,
            bool sessionBound,
            bool actorMatches,
            bool itemInHands,
            bool tableLive)
        {
            if (!online) return "game is not online";
            if (!sessionBound) return "no bound state-receiver session";
            if (!actorMatches) return "local actor is not the session's current character";
            if (!itemInHands) return "the body is not in the local player's hands";
            if (!tableLive) return "the table is no longer the live autopsy table";
            return null;
        }

        /// <summary>
        /// Removes from <paramref name="rows"/> each body that is an exact replica
        /// of <paramref name="taken"/>, walking from the end. A body that is not
        /// provably a replica (different state, or either state could not be
        /// serialized) stays and is counted in <paramref name="keptDistinct"/>;
        /// <paramref name="taken"/> itself and any non-body row are never removed.
        /// The walk stops, removing nothing more, the moment
        /// <paramref name="isCurrent"/> is false or the list no longer holds the
        /// row that was just examined. Returns the number of rows removed.
        /// </summary>
        internal static int RemoveReplicas(
            List<Item> rows,
            Item taken,
            Func<Item, string> canonical,
            Func<bool> isCurrent,
            out int keptDistinct)
        {
            keptDistinct = 0;
            if (rows == null || taken == null || canonical == null || isCurrent == null)
                return 0;
            if (!isCurrent()) return 0;

            // Serialization runs native callbacks, so the liveness check follows
            // every call to it and precedes every removal.
            string takenState = canonical(taken);
            if (!isCurrent()) return 0;

            int removed = 0;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (!isCurrent()) break;
                if (i >= rows.Count) continue;
                Item row = rows[i];
                if (!IsBody(row) || ReferenceEquals(row, taken)) continue;

                string rowState = takenState == null ? null : canonical(row);
                if (!isCurrent()) break;
                if (i >= rows.Count || !ReferenceEquals(rows[i], row)) break;
                if (takenState == null || rowState == null ||
                    !string.Equals(takenState, rowState, StringComparison.Ordinal))
                {
                    keptDistinct++;
                    continue;
                }

                rows.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// The canonical item state both sides are compared by: the whole native
        /// record, children included, or null when it cannot be produced.
        /// </summary>
        internal static string Canonical(Item item)
        {
            try
            {
                return NativeItemStateBoundary.TrySerialize(
                        item, ItemOwnershipContext.CampaignWorldState,
                        out string json, out _)
                    ? json
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Takes one log line from the session's budget. A different session
        /// object starts a fresh budget; a null session never logs.
        /// </summary>
        internal static bool TryTakeLogLine(object session)
        {
            if (session == null) return false;
            lock (LogLock)
            {
                if (!ReferenceEquals(session, logSession))
                {
                    logSession = session;
                    logLines = 0;
                }
                if (logLines >= MaxLogLinesPerSession) return false;
                logLines++;
                return true;
            }
        }

        internal static void CountKept(int keptDistinct)
        {
            if (keptDistinct > 0) keptDistinctTotal += keptDistinct;
        }

        internal static void CountRefused()
        {
            refusedTotal++;
        }

        internal static void CountSharedTable()
        {
            sharedTableTotal++;
        }

        private static bool IsBody(Item row)
        {
            return row?.definition?.type == ItemDefinition.ItemType.Body;
        }
    }
}
