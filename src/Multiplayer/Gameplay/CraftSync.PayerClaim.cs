using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Phase A WP-6 stage 2, sub-slice (ii): the item documents that a member's start claim carries, and the host's
    // read-only judgement of them. The member names the materials its start took, each as a canonical document,
    // under the personal checkpoint revision it had acknowledged when the start began. The host checks them
    // against the confirmed copy of that member's inventory and logs a verdict. No payer record is created here;
    // that is sub-slice (iii). A refusal leaves the start granted and records nothing.
    public partial class CraftSync
    {
        /// <summary>
        /// Product hook: decodes one claim document, checks that it is a valid item tree and returns its id, value and
        /// canonical bytes. Installed by the product runtime; null in the portable suites unless they install one.
        /// </summary>
        internal static CraftPayerDocumentDecoder PayerDocumentDecoder;

        internal static void InstallPayerClaimDecoder(CraftPayerDocumentDecoder decoder)
        {
            PayerDocumentDecoder = decoder;
        }

        /// <summary>The personal checkpoint revision this game had acknowledged, captured before a native start takes anything.</summary>
        internal sealed class PayerStartPrefix
        {
            internal CraftComponent Craft;
            internal long UniqueId;
            internal uint Revision;
        }

        private PayerStartPrefix payerStartPrefix;
        private readonly HashSet<string> payerClaimLoggedReasons = new HashSet<string>(StringComparer.Ordinal);

        // Called from BeginNativeCraftAsPlayer, the start's prefix. Only a clean, acknowledged personal inventory names
        // a revision: a dirty or in-flight inventory captures nothing, so its start sends no documents.
        internal void CapturePayerStartPrefix(CraftComponent craft)
        {
            payerStartPrefix = null;
            var inventory = InventorySync.Instance;
            uint revision;
            if (craft?.wgo == null || inventory == null || !inventory.TryReadPersonalCheckpointPrefix(out revision) || revision == 0U)
                return;
            payerStartPrefix = new PayerStartPrefix { Craft = craft, UniqueId = craft.wgo.unique_id, Revision = revision };
        }

        internal void ClearPayerStartPrefix()
        {
            payerStartPrefix = null;
        }

        // One start, one prefix: taking it always clears it, so a later start cannot reuse an older revision.
        private PayerStartPrefix TakePayerStartPrefix(CraftComponent craft)
        {
            PayerStartPrefix prefix = payerStartPrefix;
            payerStartPrefix = null;
            return prefix != null && ReferenceEquals(prefix.Craft, craft) ? prefix : null;
        }

        // The sender's tail for a start. Null means "send none" (count 0): the member did not take its materials under an
        // acknowledged, clean checkpoint, or a writer or bound failed. The caller sends count 0 in that case.
        private CraftPayerClaimShape BuildStartClaimShape(CraftComponent craft, CraftDefinition recipe, long uniqueId,
            PayerStartPrefix prefix)
        {
            if (prefix == null || prefix.UniqueId != uniqueId || !RecipeTakesMaterials(recipe)) return null;
            StartedJob started;
            if (!startedHere.TryGetValue(uniqueId, out started) || started == null ||
                !string.Equals(started.RecipeId, recipe.id, StringComparison.Ordinal)) return null;
            var inventory = InventorySync.Instance;
            if (inventory == null || !inventory.IsPersonalCheckpointAcknowledged(prefix.Revision)) return null;
            Item durability = recipe.takes_item_durability ? StartDurabilityItemField?.GetValue(craft) as Item : null;
            return BuildClaimShape(prefix.Revision, ClaimAmountOf(craft), started.Used, durability, recipe.takes_item_durability, PayerDocumentWriter);
        }

        // The craft amount of the start, carried in every claim tail. Out of range (never a valid start) sends 1, which
        // the host's expectation then refuses unless the recipe really takes one unit.
        internal static ushort ClaimAmountOf(CraftComponent craft)
        {
            int amount = craft == null ? 1 : craft.craft_amount;
            return (ushort)(amount >= 1 && amount <= CraftEventCodec.MaxClaimAmount ? amount : 1);
        }

        /// <summary>
        /// Builds the tail from the used items of one start: one canonical document per used item, in list order, with
        /// the durability item's index when the recipe spends one. Null when any document cannot be written or the tail
        /// would break the bounds (at most 64 documents, 15360 bytes each, 64 KiB in all).
        /// </summary>
        internal static CraftPayerClaimShape BuildClaimShape(uint revision, ushort amount, IList<Item> used, Item durabilityItem,
            bool takesDurability, Func<Item, byte[]> writer)
        {
            if (revision == 0U || used == null || used.Count == 0 || used.Count > CraftEventCodec.MaxClaimDocuments ||
                writer == null) return null;
            var documents = new byte[used.Count][];
            for (int i = 0; i < used.Count; i++)
            {
                byte[] bytes = used[i] == null ? null : writer(used[i]);
                if (bytes == null || bytes.Length == 0) return null;
                documents[i] = bytes;
            }
            byte index = CraftEventCodec.NoDurabilityIndex;
            if (takesDurability)
            {
                if (durabilityItem == null) return null;
                int found = -1;
                for (int i = 0; i < used.Count && found < 0; i++)
                    if (ReferenceEquals(used[i], durabilityItem)) found = i;
                if (found < 0 || found >= CraftEventCodec.MaxClaimDocuments) return null;
                index = (byte)found;
            }
            if (!CraftEventCodec.IsClaimTailShape(revision, index, amount, documents.Length, false) ||
                !CraftEventCodec.AreClaimDocumentsWithinBounds(documents)) return null;
            return new CraftPayerClaimShape(revision, index, amount, documents);
        }

        /// <summary>
        /// What a start of this recipe must have taken. The native count rule, read from the start accounting:
        /// <list type="bullet">
        /// <item>Each need is taken at its value times the craft amount (CraftComponent.cs:986-994).</item>
        /// <item>The durability need is not: the first need with the durability item's id is zeroed in the list
        /// (CraftComponent.cs:1045), and the durability item is taken whole as one used item (CraftComponent.cs:1035-1044).</item>
        /// <item>The other needs are removed as pieces whose values sum to the need (Item.cs:1066-1187; the pieces
        /// are the used list, CraftComponent.cs:1051-1092). So the check is a value sum per item id, not one document
        /// per need. Multiquality needs change ids and are refused.</item>
        /// </list>
        /// Null when the recipe takes no materials or the amount is outside 1 to 9999.
        /// </summary>
        internal static CraftPayerExpectation BuildExpectation(CraftDefinition recipe, int amount)
        {
            if (!RecipeTakesMaterials(recipe) || amount < 1 || amount > CraftSettlementCodec.MaxAmount) return null;
            string durabilityId = null;
            if (recipe.takes_item_durability)
            {
                int index = recipe.dur_needs_item_index;
                if (index < 0 || index >= recipe.needs.Count || recipe.needs[index] == null) return null;
                durabilityId = recipe.needs[index].id;
            }
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            bool zeroed = false;
            for (int i = 0; i < recipe.needs.Count; i++)
            {
                Item need = recipe.needs[i];
                if (need == null || string.IsNullOrEmpty(need.id) || need.value < 0) return null;
                if (durabilityId != null && !zeroed && need.id == durabilityId)
                {
                    zeroed = true;
                    continue;
                }
                long total;
                counts.TryGetValue(need.id, out total);
                counts[need.id] = total + (long)need.value * amount;
            }
            return new CraftPayerExpectation(durabilityId, counts);
        }

        // The host's judgement of one start claim. Read-only: the verdict is logged once per reason and records nothing.
        private CraftPayerClaimVerdict EvaluatePayerClaim(ulong sender,
            CraftDefinition recipe, CraftComponent craft, CraftPayerClaimShape claim,
            CraftSnapshotContext context, Func<bool> eventIsCurrent,
            out Func<bool> confirmedCopyIsCurrent)
        {
            confirmedCopyIsCurrent = null;
            if (claim == null || claim.Documents.Length == 0) return CraftPayerClaimVerdict.NoDocuments;
            var inventory = InventorySync.Instance;
            CraftPayerConfirmedLookup lookup = (ulong actorSteamId,
                out CraftPayerConfirmedCopy copy) =>
            {
                copy = null;
                return actorSteamId == sender && inventory != null &&
                    ReferenceEquals(InventorySync.Instance, inventory) &&
                    inventory.TryReadConfirmedPersonalCopy(actorSteamId,
                        context?.Session, eventIsCurrent, out copy);
            };
            CraftPayerClaimReason reason;
            CraftPayerClaimVerdict verdict = CraftPayerClaimAcceptance.Decide(claim, sender,
                BuildExpectation(recipe, claim.Amount), lookup, PayerDocumentDecoder,
                out reason, out CraftPayerConfirmedCopy confirmedCopy);
            confirmedCopyIsCurrent = confirmedCopy == null
                ? null : new Func<bool>(confirmedCopy.IsStillCurrent);
            LogPayerClaimVerdict(sender, recipe?.id, verdict, reason);
            // Logging may call host/user callbacks. Keep the full checkpoint and same actor-admission proof alive
            // across that boundary; a stale accepted result becomes a read-only refusal.
            if (verdict == CraftPayerClaimVerdict.Accepted &&
                (confirmedCopy == null || !confirmedCopy.IsStillCurrent()))
            {
                verdict = CraftPayerClaimVerdict.Refused;
                reason = CraftPayerClaimReason.SourceChanged;
                LogPayerClaimVerdict(sender, recipe?.id, verdict, reason);
            }
            return verdict;
        }

        // WP-6 stage 2 (iii-b): the host's record of an accepted member start. The station's craft amount must be the
        // claimed amount; the item hold, a RefundOwed record of the station and a failed add refuse it. Durability credit
        // follows RecordHostCustody (CraftSync.Settlement.cs). Nothing is changed on a refusal.
        private void RecordMemberStartCustody(long uniqueId, ulong payer, CraftComponent craft, CraftDefinition recipe,
            CraftPayerClaimShape claim, Func<bool> eventIsCurrent)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (eventIsCurrent == null || !eventIsCurrent() || custody == null ||
                !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody) ||
                craft?.wgo == null || recipe == null || !RecipeTakesMaterials(recipe)) return;
            int credit = 0;
            if (recipe.takes_item_durability)
            {
                float need = recipe.dur_needs_item;
                if (need < 0f || need > CraftPayerCustodyRecord.MaximumDurabilityCredit || need != Math.Floor(need)) return;
                credit = (int)need;
            }
            WorldGameObject station = craft.wgo;
            Vector3 at = station.transform.position;
            int amount = craft.craft_amount;
            string objectId = station.obj_id ?? string.Empty;
            string customTag = station.custom_tag ?? string.Empty;
            string recipeId = recipe.id;
            ulong effectivePayer = payer;
            if (!eventIsCurrent() ||
                !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody)) return;
            bool itemHoldActive = SaveCutItemHold.IsHolding;
            if (!eventIsCurrent() ||
                !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody)) return;
            MemberRecordVerdict verdict = CraftPayerMemberCustody.CreateStartRecord(custody, itemHoldActive,
                effectivePayer, Guid.NewGuid(), uniqueId, objectId, customTag,
                at.x, at.y, at.z, recipeId, amount, claim.Amount, credit, claim.DurabilityIndex,
                claim.Documents, out CraftPayerCustodyRecord record);
            if (verdict == MemberRecordVerdict.Created &&
                (!eventIsCurrent() ||
                 !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody)))
            {
                if (record != null && custody.TryGet(record.CustodyId,
                        out CraftPayerCustodyRecord current) && ReferenceEquals(current, record))
                    custody.TryRetire(record.CustodyId);
                return;
            }
            if (verdict == MemberRecordVerdict.Created)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Recorded the member-paid materials of {recipe.id} on {station.obj_id} (uid={uniqueId}).");
                // A logger is a callback too. If it replaced this actor's accepted checkpoint after insertion,
                // retire only the exact record just added before returning to the event handler.
                if ((!eventIsCurrent() ||
                     !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody)) &&
                    record != null && custody.TryGet(record.CustodyId,
                        out CraftPayerCustodyRecord afterLog) && ReferenceEquals(afterLog, record))
                    custody.TryRetire(record.CustodyId);
            }
            else
                CoopMod.Logger.LogWarning($"{LogPrefix} The member-paid materials of {recipe.id} on {station.obj_id} were not recorded ({verdict}).");
        }
        private void LogPayerClaimVerdict(ulong sender, string recipeId, CraftPayerClaimVerdict verdict, CraftPayerClaimReason reason)
        {
            if (!payerClaimLoggedReasons.Add(verdict + ":" + reason)) return;
            string text = $"{LogPrefix} Start documents from {sender} for '{recipeId}': {verdict} ({reason}). " +
                "An accepted start is recorded as the payer's custody; any other verdict is not.";
            if (verdict == CraftPayerClaimVerdict.Refused) CoopMod.Logger.LogWarning(text);
            else CoopMod.Logger.LogInfo(text);
        }
    }
}
