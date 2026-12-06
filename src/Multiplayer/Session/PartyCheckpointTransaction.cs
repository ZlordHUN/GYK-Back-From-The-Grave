using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What one actor's party-receipt confirmation did.</summary>
    public enum PartyTransactionVerdict : byte
    {
        /// <summary>Nothing was accepted.</summary>
        Refused = 0,

        /// <summary>The actor's exact expected receipt digest was accepted.</summary>
        Confirmed = 1,

        /// <summary>The actor had already confirmed this exact receipt.</summary>
        Duplicate = 2,

        /// <summary>The actor is not part of the bound active party.</summary>
        UnknownActor = 3,

        /// <summary>The confirmation names another head revision.</summary>
        WrongHead = 4,

        /// <summary>The digest is not the canonical receipt this transaction expects.</summary>
        WrongDigest = 5
    }

    /// <summary>
    /// The host's full active-party transaction for one exact checkpoint head.
    ///
    /// It holds one expected canonical receipt per active roster member and accepts
    /// only that member's exact receipt digest at the bound head. A confirmation
    /// proves that the member derived the host's canonical party receipt; it does
    /// not prove the member installed its own record, which only that member's
    /// local install path can do. Every member is tracked independently; one
    /// member's duplicate, stale or foreign confirmation changes nothing else.
    ///
    /// The transaction is copied, bounded to the active roster and reads no clock.
    /// </summary>
    public sealed class PartyCheckpointTransaction
    {
        private sealed class Member
        {
            internal ulong ActorSteamId;
            internal byte[] ExpectedReceiptDigest;
            internal PartyCheckpointLoadReceipt ExpectedReceipt;
            internal bool Confirmed;
        }

        private readonly PartyCheckpointConvergenceBinding binding;
        private readonly Member[] members;
        private readonly byte[] headDigest;

        private PartyCheckpointTransaction(PartyCheckpointConvergenceBinding ownedBinding,
            Member[] ownedMembers)
        {
            binding = ownedBinding;
            members = ownedMembers;
            headDigest = ownedBinding.CopyHeadDigest();
        }

        /// <summary>The exact active-party binding this transaction judges.</summary>
        public PartyCheckpointConvergenceBinding Binding => binding;

        /// <summary>The campaign of the bound head.</summary>
        public Guid CampaignId => binding.CampaignId;

        /// <summary>The exact head revision every confirmation must name.</summary>
        public ulong HeadRevision => binding.HeadRevision;

        /// <summary>How many active members must confirm.</summary>
        public int RequiredCount => members.Length;

        /// <summary>How many active members have confirmed their exact receipt.</summary>
        public int ConfirmedCount
        {
            get
            {
                int count = 0;
                for (int index = 0; index < members.Length; index++)
                    if (members[index].Confirmed) count++;
                return count;
            }
        }

        /// <summary>Whether every active member confirmed the exact receipt.</summary>
        public bool IsConverged => ConfirmedCount == members.Length;

        /// <summary>
        /// Create the full-party transaction from one binding and the expected
        /// canonical receipt of every active roster member. Every receipt has to
        /// name the binding's roster, actor, campaign and head, and its digest is
        /// computed here rather than accepted from the caller.
        /// </summary>
        public static bool TryCreate(PartyCheckpointConvergenceBinding binding,
            IList<PartyCheckpointLoadReceipt> expectedReceipts,
            out PartyCheckpointTransaction transaction)
        {
            transaction = null;
            if (binding == null || expectedReceipts == null ||
                expectedReceipts.Count != binding.ActiveCount) return false;
            var members = new Member[binding.ActiveCount];
            for (int index = 0; index < binding.ActiveCount; index++)
            {
                ulong actor = binding.GetActive(index);
                PartyCheckpointLoadReceipt receipt = FindReceipt(expectedReceipts, actor);
                if (receipt == null || receipt.LocalActor != actor ||
                    receipt.CampaignId != binding.CampaignId ||
                    receipt.HeadRevision != binding.HeadRevision ||
                    receipt.ActiveCount != binding.ActiveCount ||
                    !PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(),
                        binding.CopyHeadDigest()))
                    return false;
                var member = new Member
                {
                    ActorSteamId = actor,
                    ExpectedReceipt = receipt,
                    ExpectedReceiptDigest = ReceiptDigest(receipt)
                };
                if (member.ExpectedReceiptDigest == null) return false;
                members[index] = member;
            }
            transaction = new PartyCheckpointTransaction(binding, members);
            return true;
        }

        /// <summary>
        /// Accept one actor's confirmation of its canonical receipt. The digest is
        /// the SHA-256 of the exact receipt bytes the actor built; an expected
        /// receipt for another actor, another head or another digest is refused.
        /// </summary>
        public PartyTransactionVerdict Confirm(ulong actorSteamId,
            ulong headRevision, byte[] receiptDigest)
        {
            if (actorSteamId == 0UL || receiptDigest == null ||
                receiptDigest.Length != PartyCheckpointLoadPolicy.DigestBytes)
                return PartyTransactionVerdict.Refused;
            if (headRevision != binding.HeadRevision)
                return PartyTransactionVerdict.WrongHead;
            Member member = FindMember(actorSteamId);
            if (member == null) return PartyTransactionVerdict.UnknownActor;
            if (!PartyCheckpointLoad.SameBytes(receiptDigest,
                    member.ExpectedReceiptDigest))
                return PartyTransactionVerdict.WrongDigest;
            if (member.Confirmed) return PartyTransactionVerdict.Duplicate;
            member.Confirmed = true;
            return PartyTransactionVerdict.Confirmed;
        }

        /// <summary>Whether one active member has confirmed its exact receipt.</summary>
        public bool IsConfirmed(ulong actorSteamId)
        {
            Member member = FindMember(actorSteamId);
            return member != null && member.Confirmed;
        }

        /// <summary>
        /// Forget one member's confirmation when the host observes a new exact
        /// peer admission for the same Steam actor. The expected receipt remains
        /// unchanged; only that actor must confirm it again.
        /// </summary>
        public bool ResetConfirmation(ulong actorSteamId)
        {
            Member member = FindMember(actorSteamId);
            if (member == null) return false;
            bool wasConfirmed = member.Confirmed;
            member.Confirmed = false;
            return wasConfirmed;
        }

        /// <summary>The active members that have not confirmed yet, ascending.</summary>
        public ulong[] CopyMissingActors()
        {
            var missing = new List<ulong>();
            for (int index = 0; index < members.Length; index++)
                if (!members[index].Confirmed) missing.Add(members[index].ActorSteamId);
            return missing.ToArray();
        }

        /// <summary>The exact canonical receipt expected from one active member.</summary>
        public bool TryGetExpectedReceipt(ulong actorSteamId,
            out PartyCheckpointLoadReceipt receipt)
        {
            Member member = FindMember(actorSteamId);
            receipt = member == null ? null : member.ExpectedReceipt;
            return receipt != null;
        }

        internal static byte[] ReceiptDigest(PartyCheckpointLoadReceipt receipt)
        {
            if (receipt == null) return null;
            return PartyCheckpointLoadReceipt.Hash(
                new List<byte>(receipt.CopyBytes()));
        }

        private Member FindMember(ulong actor)
        {
            for (int index = 0; index < members.Length; index++)
                if (members[index].ActorSteamId == actor) return members[index];
            return null;
        }

        private static PartyCheckpointLoadReceipt FindReceipt(
            IList<PartyCheckpointLoadReceipt> receipts, ulong actor)
        {
            for (int index = 0; index < receipts.Count; index++)
                if (receipts[index] != null && receipts[index].LocalActor == actor)
                    return receipts[index];
            return null;
        }
    }
}
