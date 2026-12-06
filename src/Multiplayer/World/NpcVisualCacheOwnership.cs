using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The owner kind in the NPC visual frame header (payload version 8,
    /// protocol revision 66). The values are the arbiter's PresentationOwner
    /// values (PlayerPresentationArbiter.cs), not a second enumeration.
    ///
    /// Every NPC visual frame is written on the generic lane. Zero and any
    /// value above the last owner are invalid. A valid value for another lane
    /// (fishing, formation) is refused by the gate: no NPC frame is written
    /// on those lanes. The cutscene and NPC-interaction split stays with the
    /// receiver's own classification, because the enumeration has no lane for
    /// either.
    /// </summary>
    internal static class NpcVisualPoseOwnerKind
    {
        /// <summary>PresentationOwner.Generic, the only lane an NPC visual frame is admitted on.</summary>
        internal const byte Generic = 1;

        /// <summary>PresentationOwner.Formation, the last defined owner value.</summary>
        internal const byte LastDefined = 3;

        /// <summary>True for a value that names a real presentation owner.</summary>
        internal static bool IsValid(byte ownerKind)
        {
            return ownerKind >= Generic && ownerKind <= LastDefined;
        }

        /// <summary>The receive gate: the frame must name the generic lane.</summary>
        internal static bool IsAdmitted(byte ownerKind)
        {
            return ownerKind == Generic;
        }

        /// <summary>Writes the owner kind. Throws for an invalid value, so nothing is sent.</summary>
        internal static void Write(BinaryWriter writer, byte ownerKind)
        {
            if (writer == null || !IsValid(ownerKind))
                throw new InvalidDataException("NPC visual owner kind is not valid");
            writer.Write(ownerKind);
        }

        /// <summary>
        /// Reads one owner kind and returns true only when the gate admits it.
        /// False for a short read or for a refused value.
        /// </summary>
        internal static bool TryReadAdmitted(BinaryReader reader)
        {
            if (reader == null)
                return false;
            try
            {
                return IsAdmitted(reader.ReadByte());
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Receipt proving that the current received NPC cache belongs to one exact
    /// selected presentation in one authenticated world lifetime.
    /// </summary>
    internal sealed class NpcVisualCacheOwnerReceipt
    {
        internal NpcVisualCacheOwnerReceipt(
            ulong senderSteamId,
            object presentationIdentity,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            SenderSteamId = senderSteamId;
            PresentationIdentity = presentationIdentity;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            SaveIdentity = saveIdentity;
        }

        internal ulong SenderSteamId { get; }
        internal object PresentationIdentity { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal object SaveIdentity { get; }
    }

    internal sealed class NpcVisualCacheRetirement
    {
        internal NpcVisualCacheRetirement(
            NpcVisualCacheOwnerReceipt owner,
            object guard,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            Owner = owner;
            Guard = guard;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            SaveIdentity = saveIdentity;
        }

        internal NpcVisualCacheOwnerReceipt Owner { get; }
        internal object Guard { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal object SaveIdentity { get; }
    }

    internal sealed class NpcVisualCacheNonNpcReceipt
    {
        internal NpcVisualCacheNonNpcReceipt(
            ulong senderSteamId,
            bool cutsceneOwned,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            SenderSteamId = senderSteamId;
            CutsceneOwned = cutsceneOwned;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            SaveIdentity = saveIdentity;
        }

        internal ulong SenderSteamId { get; }
        internal bool CutsceneOwned { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal object SaveIdentity { get; }
    }

    /// <summary>
    /// Tiny exact-owner fence around NpcVisualSync's received cache. Detaching
    /// advances an opaque transition guard before callback-capable native cleanup.
    /// </summary>
    internal sealed class NpcVisualCacheOwnership
    {
        private NpcVisualCacheOwnerReceipt current;
        private NpcVisualCacheNonNpcReceipt currentNonNpc;
        private object transition = new object();

        internal NpcVisualCacheOwnerReceipt Current => current;
        internal NpcVisualCacheNonNpcReceipt CurrentNonNpc => currentNonNpc;
        internal object Transition => transition;

        internal bool IsCurrent(NpcVisualCacheOwnerReceipt expected)
        {
            return expected != null && ReferenceEquals(current, expected);
        }

        internal bool IsCurrentUnownedTransition(object expectedTransition)
        {
            return expectedTransition != null && current == null &&
                ReferenceEquals(transition, expectedTransition);
        }

        internal bool IsCurrentNonNpcSource(
            ulong senderSteamId,
            bool cutsceneOwned,
            object expectedTransition,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            return current == null && expectedTransition != null &&
                ReferenceEquals(transition, expectedTransition) &&
                SameNonNpcOwner(
                    currentNonNpc,
                    senderSteamId,
                    cutsceneOwned,
                    worldNamespace,
                    worldGeneration,
                    saveIdentity);
        }

        internal bool TryTag(
            NpcVisualCacheOwnerReceipt candidate)
        {
            if (!IsValid(candidate))
                return false;
            if (current != null)
            {
                return SameOwner(current, candidate);
            }

            current = candidate;
            currentNonNpc = null;
            transition = new object();
            return true;
        }

        /// <summary>
        /// Production receive-preparation branch shared with controlled-leaf
        /// tests. A valid cutscene authorizer wins over NPC attribution. Cache
        /// retirement is detached before the supplied native cleanup callback;
        /// the exact transition is checked again afterward so an older host or
        /// cutscene packet cannot overwrite a reentrant NPC successor.
        /// </summary>
        internal bool TryPrepareReceive(
            bool cutsceneAuthorizedAtEntry,
            ulong packetSenderSteamId,
            NpcVisualCacheOwnerReceipt npcCandidate,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity,
            bool hasUnownedCache,
            Func<bool> isNpcCandidateCurrent,
            Func<bool> isNonNpcPacketCurrent,
            Action<NpcVisualCacheRetirement> retireDetachedCache,
            out NpcVisualCacheOwnerReceipt acceptedOwner,
            out object acceptedTransition,
            out bool npcOwnedPacket)
        {
            acceptedOwner = null;
            acceptedTransition = null;
            npcOwnedPacket = false;
            if (packetSenderSteamId == 0UL || worldNamespace == null ||
                worldGeneration == 0UL ||
                saveIdentity == null || isNonNpcPacketCurrent == null ||
                retireDetachedCache == null ||
                (!cutsceneAuthorizedAtEntry && npcCandidate != null &&
                 (!IsValid(npcCandidate) || isNpcCandidateCurrent == null)))
            {
                return false;
            }

            bool npcOwnsPacket = !cutsceneAuthorizedAtEntry &&
                npcCandidate != null;
            NpcVisualCacheOwnerReceipt previous = current;
            if (!npcOwnsPacket)
            {
                NpcVisualCacheNonNpcReceipt previousNonNpc = currentNonNpc;
                bool sameNonNpcStream = previous == null &&
                    SameNonNpcOwner(
                        previousNonNpc,
                        packetSenderSteamId,
                        cutsceneAuthorizedAtEntry,
                        worldNamespace,
                        worldGeneration,
                        saveIdentity);
                object expectedTransition = transition;
                if (previous != null)
                {
                    if (!TryDetach(
                            previous.SenderSteamId,
                            previous.PresentationIdentity,
                            out NpcVisualCacheRetirement retirement))
                    {
                        return false;
                    }

                    expectedTransition = retirement.Guard;
                    retireDetachedCache(retirement);
                }
                else if (!sameNonNpcStream &&
                    (previousNonNpc != null || hasUnownedCache))
                {
                    if (!TryBeginUnownedRetirement(
                            worldNamespace,
                            worldGeneration,
                            saveIdentity,
                            out NpcVisualCacheRetirement retirement))
                    {
                        return false;
                    }

                    expectedTransition = retirement.Guard;
                    retireDetachedCache(retirement);
                }

                NpcVisualCacheNonNpcReceipt expectedNonNpc =
                    sameNonNpcStream ? previousNonNpc : null;
                if (!IsCurrentUnownedTransition(expectedTransition) ||
                    !ReferenceEquals(currentNonNpc, expectedNonNpc) ||
                    !isNonNpcPacketCurrent() ||
                    !IsCurrentUnownedTransition(expectedTransition) ||
                    !ReferenceEquals(currentNonNpc, expectedNonNpc))
                {
                    return false;
                }

                if (!sameNonNpcStream)
                {
                    currentNonNpc = new NpcVisualCacheNonNpcReceipt(
                        packetSenderSteamId,
                        cutsceneAuthorizedAtEntry,
                        worldNamespace,
                        worldGeneration,
                        saveIdentity);
                    transition = new object();
                }

                acceptedTransition = expectedTransition;
                if (!sameNonNpcStream)
                    acceptedTransition = transition;
                return true;
            }

            object expectedNpcTransition = transition;
            bool sameCurrentNpcOwner = previous != null &&
                SameOwner(previous, npcCandidate);
            if (previous != null && !SameOwner(previous, npcCandidate))
            {
                if (!TryDetach(
                        previous.SenderSteamId,
                        previous.PresentationIdentity,
                        out NpcVisualCacheRetirement retirement))
                {
                    return false;
                }

                expectedNpcTransition = retirement.Guard;
                retireDetachedCache(retirement);
            }
            else if (previous == null &&
                (currentNonNpc != null || hasUnownedCache))
            {
                if (!TryBeginUnownedRetirement(
                        npcCandidate.WorldNamespace,
                        npcCandidate.WorldGeneration,
                        npcCandidate.SaveIdentity,
                        out NpcVisualCacheRetirement retirement))
                {
                    return false;
                }

                expectedNpcTransition = retirement.Guard;
                retireDetachedCache(retirement);
            }

            bool transitionStillExact = sameCurrentNpcOwner
                ? ReferenceEquals(current, previous) &&
                  ReferenceEquals(transition, expectedNpcTransition)
                : current == null && currentNonNpc == null &&
                  ReferenceEquals(transition, expectedNpcTransition);
            if (!transitionStillExact || !isNpcCandidateCurrent() ||
                (sameCurrentNpcOwner
                    ? !ReferenceEquals(current, previous) ||
                      !ReferenceEquals(transition, expectedNpcTransition)
                    : current != null || currentNonNpc != null ||
                      !ReferenceEquals(transition, expectedNpcTransition)))
                return false;

            NpcVisualCacheOwnerReceipt selected = current;
            if (selected == null)
            {
                if (!TryTag(npcCandidate))
                    return false;
                selected = current;
            }
            object acceptedNpcTransition = transition;
            if (!SameOwner(selected, npcCandidate) ||
                !isNpcCandidateCurrent() ||
                !IsCurrent(selected) ||
                !ReferenceEquals(current, selected) ||
                !ReferenceEquals(transition, acceptedNpcTransition))
            {
                return false;
            }

            acceptedOwner = selected;
            acceptedTransition = transition;
            npcOwnedPacket = true;
            return ReferenceEquals(current, selected) &&
                ReferenceEquals(transition, acceptedTransition);
        }

        internal bool TryDetach(
            ulong expectedSenderSteamId,
            object expectedPresentationIdentity,
            out NpcVisualCacheRetirement retirement)
        {
            retirement = null;
            NpcVisualCacheOwnerReceipt captured = current;
            if (captured == null || expectedSenderSteamId == 0UL ||
                expectedPresentationIdentity == null ||
                captured.SenderSteamId != expectedSenderSteamId ||
                !ReferenceEquals(captured.PresentationIdentity,
                    expectedPresentationIdentity))
            {
                return false;
            }

            current = null;
            currentNonNpc = null;
            transition = new object();
            retirement = new NpcVisualCacheRetirement(
                captured,
                transition,
                captured.WorldNamespace,
                captured.WorldGeneration,
                captured.SaveIdentity);
            return true;
        }

        internal bool TryBeginUnownedRetirement(
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity,
            out NpcVisualCacheRetirement retirement)
        {
            retirement = null;
            if (current != null || worldNamespace == null ||
                worldGeneration == 0UL || saveIdentity == null)
            {
                return false;
            }

            transition = new object();
            currentNonNpc = null;
            retirement = new NpcVisualCacheRetirement(
                null,
                transition,
                worldNamespace,
                worldGeneration,
                saveIdentity);
            return true;
        }

        internal bool IsCurrentRetirement(
            NpcVisualCacheRetirement retirement,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            return retirement != null && retirement.Guard != null &&
                current == null && currentNonNpc == null &&
                ReferenceEquals(transition, retirement.Guard) &&
                ReferenceEquals(retirement.WorldNamespace, worldNamespace) &&
                retirement.WorldGeneration == worldGeneration &&
                ReferenceEquals(retirement.SaveIdentity, saveIdentity);
        }

        internal void Reset()
        {
            current = null;
            currentNonNpc = null;
            transition = new object();
        }

        internal void InvalidateRetirements()
        {
            transition = new object();
        }

        private static bool IsValid(NpcVisualCacheOwnerReceipt receipt)
        {
            return receipt != null && receipt.SenderSteamId != 0UL &&
                receipt.PresentationIdentity != null &&
                receipt.WorldNamespace != null && receipt.WorldGeneration != 0UL &&
                receipt.SaveIdentity != null;
        }

        private static bool SameOwner(
            NpcVisualCacheOwnerReceipt left,
            NpcVisualCacheOwnerReceipt right)
        {
            return left.SenderSteamId == right.SenderSteamId &&
                ReferenceEquals(left.PresentationIdentity,
                    right.PresentationIdentity) &&
                ReferenceEquals(left.WorldNamespace, right.WorldNamespace) &&
                left.WorldGeneration == right.WorldGeneration &&
                ReferenceEquals(left.SaveIdentity, right.SaveIdentity);
        }

        private static bool SameNonNpcOwner(
            NpcVisualCacheNonNpcReceipt receipt,
            ulong senderSteamId,
            bool cutsceneOwned,
            object worldNamespace,
            ulong worldGeneration,
            object saveIdentity)
        {
            return receipt != null &&
                receipt.SenderSteamId == senderSteamId &&
                receipt.CutsceneOwned == cutsceneOwned &&
                ReferenceEquals(receipt.WorldNamespace, worldNamespace) &&
                receipt.WorldGeneration == worldGeneration &&
                ReferenceEquals(receipt.SaveIdentity, saveIdentity);
        }
    }
}
