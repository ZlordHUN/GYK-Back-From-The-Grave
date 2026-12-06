using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One globally reserved, reference-pinned carried-item save mutation.
    /// This class deliberately knows nothing about the active player: callers
    /// must capture and authorize the native objects before supplying them.
    /// </summary>
    internal sealed class OverheadItemSaveMutation
    {
        internal const string Marker = "_coop_was_overhead";

        private static object activeReservation;

        private readonly object reservation;
        private readonly object sync = new object();
        private IList<Item> inventory;
        private Item item;
        private IList<string> parameterNames;
        private IList<float> parameterValues;
        private string[] originalNames;
        private int[] originalValueBits;
        private int originalNameCount;
        private int originalValueCount;
        private int markerIndex = -1;
        private int originalMarkerBits;
        private bool markerUpdateAttempted;
        private bool markerNameAddAttempted;
        private bool markerValueAddAttempted;
        private bool itemAddAttempted;
        private bool applyStarted;
        private bool finished;
        private bool cleanupSucceeded;
        private string cleanupFailure;

        private OverheadItemSaveMutation(object reservation)
        {
            this.reservation = reservation;
        }

        internal static bool TryBegin(out OverheadItemSaveMutation mutation)
        {
            mutation = null;
            object token = new object();
            var candidate = new OverheadItemSaveMutation(token);
            if (!ReferenceEquals(
                    Interlocked.CompareExchange(ref activeReservation, token, null),
                    null))
            {
                return false;
            }

            mutation = candidate;
            return true;
        }

        internal bool TryApply(
            IList<Item> capturedInventory,
            Item capturedItem,
            IList<string> capturedParameterNames,
            IList<float> capturedParameterValues,
            out string failure)
        {
            failure = null;
            lock (sync)
            {
                if (finished || !OwnsReservation())
                {
                    failure = "The save invocation no longer owns its reservation.";
                    return false;
                }
                if (applyStarted)
                {
                    failure = "A save invocation can apply at most one carried-item mutation.";
                    return false;
                }
                applyStarted = true;
                if (capturedInventory == null || capturedItem == null ||
                    capturedParameterNames == null || capturedParameterValues == null)
                {
                    failure = "The captured inventory or item parameters are unavailable.";
                    return false;
                }

                int markerOccurrences = 0;
                int exactItemOccurrences = 0;
                int foundMarkerIndex = -1;
                for (int i = 0; i < capturedInventory.Count; i++)
                {
                    if (ReferenceEquals(capturedInventory[i], capturedItem))
                        exactItemOccurrences++;
                }
                if (capturedParameterNames.Count != capturedParameterValues.Count)
                {
                    failure = "The captured item parameter lists have different lengths.";
                    return false;
                }
                for (int i = 0; i < capturedParameterNames.Count; i++)
                {
                    if (capturedParameterNames[i] == Marker)
                    {
                        markerOccurrences++;
                        foundMarkerIndex = i;
                    }
                }
                if (exactItemOccurrences != 0 || markerOccurrences > 1)
                {
                    failure = "The carried item or marker is already present ambiguously.";
                    return false;
                }

                inventory = capturedInventory;
                item = capturedItem;
                parameterNames = capturedParameterNames;
                parameterValues = capturedParameterValues;
                originalNameCount = parameterNames.Count;
                originalValueCount = parameterValues.Count;
                markerIndex = foundMarkerIndex;
                originalNames = new string[originalNameCount];
                originalValueBits = new int[originalValueCount];
                for (int i = 0; i < originalNameCount; i++)
                    originalNames[i] = parameterNames[i];
                for (int i = 0; i < originalValueCount; i++)
                    originalValueBits[i] = ToBits(parameterValues[i]);
                if (markerIndex >= 0)
                    originalMarkerBits = ToBits(parameterValues[markerIndex]);

                // Mark each operation as attempted before invoking IList. This
                // lets rollback repair a collection that mutates and then throws.
                if (markerIndex >= 0)
                {
                    markerUpdateAttempted = true;
                    parameterValues[markerIndex] = 1f;
                }
                else
                {
                    markerNameAddAttempted = true;
                    parameterNames.Add(Marker);
                    markerValueAddAttempted = true;
                    parameterValues.Add(1f);
                }

                itemAddAttempted = true;
                inventory.Add(item);
                return true;
            }
        }

        /// <summary>
        /// Roll back only the exact references captured by TryApply. Repeated
        /// calls are idempotent and only the owning token can release the global
        /// reservation.
        /// </summary>
        internal bool TryRollback(out string failure)
        {
            lock (sync)
            {
                if (finished)
                {
                    failure = cleanupFailure;
                    return cleanupSucceeded;
                }

                var problems = new List<string>();
                try { RollBackInventory(problems); }
                catch (Exception exception)
                {
                    problems.Add("Inventory rollback failed: " + exception.Message);
                }
                try { RollBackMarker(problems); }
                catch (Exception exception)
                {
                    problems.Add("Marker rollback failed: " + exception.Message);
                }

                cleanupSucceeded = problems.Count == 0;
                cleanupFailure = cleanupSucceeded ? null : string.Join(" ", problems);
                finished = true;
                bool released = ReferenceEquals(
                    Interlocked.CompareExchange(ref activeReservation, null, reservation),
                    reservation);
                if (!released)
                {
                    cleanupSucceeded = false;
                    cleanupFailure = Append(cleanupFailure,
                        "The save invocation did not own the active reservation at cleanup.");
                }

                failure = cleanupFailure;
                return cleanupSucceeded;
            }
        }

        internal static Exception FinalizerResult(
            Exception originalException, bool rootsCurrent, bool cleanupSucceeded)
        {
            if (originalException != null) return originalException;
            return rootsCurrent && cleanupSucceeded
                ? null
                : new InvalidOperationException(
                    "Carried-item save injection could not be safely rolled back; serialization was refused.");
        }

        internal static bool HasCurrentAuthorityBoundary(
            bool inLobby,
            bool onlineEnabledAtCapture,
            bool onlineEnabledNow,
            bool onlineHostAtCapture,
            bool onlineHostNow,
            bool gameStarted,
            bool waitingForNativeLoad,
            ulong actorSteamId,
            ulong lobbyOwnerSteamId,
            object capturedActorSession,
            object currentActorSession,
            object capturedTransport,
            object currentTransport)
        {
            return inLobby &&
                onlineEnabledAtCapture == onlineEnabledNow &&
                onlineHostAtCapture == onlineHostNow &&
                (!onlineEnabledAtCapture || onlineHostAtCapture) &&
                gameStarted && !waitingForNativeLoad &&
                actorSteamId != 0UL && actorSteamId == lobbyOwnerSteamId &&
                capturedActorSession != null &&
                ReferenceEquals(capturedActorSession, currentActorSession) &&
                capturedTransport != null &&
                ReferenceEquals(capturedTransport, currentTransport);
        }

        private bool OwnsReservation() => ReferenceEquals(
            Volatile.Read(ref activeReservation), reservation);

        private void RollBackInventory(List<string> problems)
        {
            if (!itemAddAttempted || inventory == null) return;

            int itemIndex = -1;
            int occurrences = 0;
            for (int i = 0; i < inventory.Count; i++)
            {
                if (!ReferenceEquals(inventory[i], item)) continue;
                occurrences++;
                itemIndex = i;
            }
            if (occurrences == 0) return;
            if (occurrences != 1)
            {
                problems.Add("The captured inventory changed ambiguously after injection.");
                return;
            }
            inventory.RemoveAt(itemIndex);
        }

        private void RollBackMarker(List<string> problems)
        {
            if (markerUpdateAttempted)
            {
                if (markerIndex < 0 || markerIndex >= parameterValues.Count ||
                    !HasOriginalParameterLayout())
                {
                    problems.Add("The captured marker entry changed ambiguously after injection.");
                    return;
                }
                int currentBits = ToBits(parameterValues[markerIndex]);
                int injectedBits = ToBits(1f);
                if (currentBits == injectedBits)
                    parameterValues[markerIndex] = FromBits(originalMarkerBits);
                else if (currentBits != originalMarkerBits)
                    problems.Add("The captured marker value changed ambiguously after injection.");
                return;
            }

            if (!markerNameAddAttempted && !markerValueAddAttempted) return;
            if (!HasOriginalAppendLayout(out bool hasAppendedName, out bool hasAppendedValue))
            {
                problems.Add("The captured marker lists changed ambiguously after injection.");
                return;
            }
            if (hasAppendedValue) parameterValues.RemoveAt(originalValueCount);
            if (hasAppendedName) parameterNames.RemoveAt(originalNameCount);
        }

        private static int ToBits(float value) => BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        private static float FromBits(int bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

        private bool HasOriginalParameterLayout()
        {
            if (parameterNames == null || parameterValues == null ||
                parameterNames.Count != originalNameCount ||
                parameterValues.Count != originalValueCount)
            {
                return false;
            }
            for (int i = 0; i < originalNameCount; i++)
            {
                if (parameterNames[i] != originalNames[i]) return false;
            }
            for (int i = 0; i < originalValueCount; i++)
            {
                if (i != markerIndex && ToBits(parameterValues[i]) != originalValueBits[i])
                    return false;
            }
            return markerIndex < 0 || markerIndex < parameterNames.Count &&
                parameterNames[markerIndex] == Marker;
        }

        private bool HasOriginalAppendLayout(out bool hasAppendedName, out bool hasAppendedValue)
        {
            hasAppendedName = false;
            hasAppendedValue = false;
            if (parameterNames == null || parameterValues == null ||
                parameterNames.Count < originalNameCount ||
                parameterValues.Count < originalValueCount ||
                parameterNames.Count > originalNameCount + 1 ||
                parameterValues.Count > originalValueCount + 1)
            {
                return false;
            }
            hasAppendedName = parameterNames.Count == originalNameCount + 1;
            hasAppendedValue = parameterValues.Count == originalValueCount + 1;
            if ((hasAppendedName && !markerNameAddAttempted) ||
                (hasAppendedValue && !markerValueAddAttempted) ||
                (hasAppendedName && parameterNames[originalNameCount] != Marker) ||
                (hasAppendedValue && ToBits(parameterValues[originalValueCount]) != ToBits(1f)))
            {
                return false;
            }
            for (int i = 0; i < originalNameCount; i++)
            {
                if (parameterNames[i] != originalNames[i]) return false;
            }
            for (int i = 0; i < originalValueCount; i++)
            {
                if (ToBits(parameterValues[i]) != originalValueBits[i]) return false;
            }
            return true;
        }

        private static string Append(string first, string second) =>
            string.IsNullOrEmpty(first) ? second : first + " " + second;
    }
}
