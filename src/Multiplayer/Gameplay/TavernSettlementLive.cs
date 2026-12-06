using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's live campaign part of tavern.settlement:v1 (notes FG). It runs once on the host's copy: the
    /// cashbox's items, money and reputation, or the barmen's items and the key quest check. It writes no
    /// member's purse. <see cref="CreditCashbox"/> and <see cref="CreditReport"/> are the personal part, which
    /// each opener's game runs for its own purse once the grant arrives.
    /// </summary>
    internal sealed class TavernSettlementLive : ITavernSettlementEffects, ITavernEventReportWitness
    {
        private const string TavernBarmanObjectId = "npc_tavern_barman";
        private const string TavernCashboxObjectId = "tavern_cashbox";
        private const string TavernEventCraftStationObjectId = "players_tavern_builddesk";
        internal static readonly TavernSettlementLive Effects = new TavernSettlementLive();

        public bool TrySettle(byte kind, long targetUniqueId, string eventId, out TavernSettlementReceipt receipt)
        {
            receipt = null;
            if (MainGame.me == null || MainGame.me.save == null || MainGame.me.player == null)
                return false;
            if (kind == TavernSettlementWire.CashboxKind)
                return SettleCashbox(targetUniqueId, out receipt);
            if (kind == TavernSettlementWire.EventReportKind)
                return SettleReport(targetUniqueId, eventId, out receipt);
            return false;
        }

        public bool TryAuthorizeEventReport(TavernSettlementBook book, ulong epoch, ulong actorSteamId,
            long targetUniqueId, string eventId, float now, long expectedCraftStationUniqueId, ulong expectedOperationId)
        {
            if (book == null || !TavernEventReportPolicy.IsSupportedEventId(eventId) ||
                !TryGetCanonicalBarmen(out WorldGameObject barmen) || barmen.unique_id != targetUniqueId)
                return false;

            return book.TryConsumeEventReportWitness(epoch, actorSteamId, targetUniqueId, eventId, now,
                expectedCraftStationUniqueId, expectedOperationId);
        }

        /// <summary>The single live barman actor used by the reviewed event graphs and report node.</summary>
        internal static bool TryGetCanonicalBarmen(out WorldGameObject barmen)
        {
            barmen = null;
            WorldZone zone = WorldZone.GetZoneByID("players_tavern", false);
            List<WorldGameObject> inZone = zone == null ? null : zone.GetZoneWGOs();
            if (inZone == null)
                return false;

            foreach (WorldGameObject candidate in inZone)
            {
                if (candidate == null || candidate.obj_id != TavernBarmanObjectId)
                    continue;
                if (barmen != null)
                    return false;
                barmen = candidate;
            }

            return barmen != null && barmen.unique_id > 0L && barmen.data != null && barmen.data.inventory != null &&
                ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(barmen.unique_id, false), barmen);
        }

        /// <summary>True only for the canonical event build desk in the players' tavern zone.</summary>
        internal static bool IsCanonicalEventCraftStation(long stationUniqueId)
        {
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            return station != null && station.obj_id == TavernEventCraftStationObjectId && IsTavernZoneObject(station);
        }

        /// <summary>Records the accepted native start before an automatic recipe can finish, including a zero-time craft.</summary>
        internal static bool NoteAcceptedEventStart(ulong actorSteamId, long stationUniqueId, string craftId,
            ulong operationId, float now)
        {
            HostCommandComposition host = HostCommandComposition.Current;
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            CraftDefinition recipe = GameBalance.me == null || string.IsNullOrEmpty(craftId)
                ? null : GameBalance.me.GetDataOrNull<CraftDefinition>(craftId);
            if (host == null || actorSteamId == 0UL || station == null ||
                !IsCanonicalEventCraftStation(stationUniqueId) || recipe == null || recipe.id != craftId ||
                !TavernEventReportPolicy.IsReviewedAutomaticCraft(craftId, recipe.is_auto))
                return false;

            return host.TavernSettlements.NoteEventCraftStart(host.TavernSettlements.SessionEpoch, actorSteamId,
                stationUniqueId, craftId, operationId, now);
        }

        /// <summary>
        /// Records one native event completion only after its exact accepted start was consumed. The native callback's
        /// operation is also checked against CraftSync's payer custody before this method is reached.
        /// </summary>
        internal static bool ObserveNativeEventCompletion(ulong actorSteamId, long stationUniqueId, string craftId,
            ulong operationId, float now)
        {
            HostCommandComposition host = HostCommandComposition.Current;
            CraftDefinition recipe = GameBalance.me == null || string.IsNullOrEmpty(craftId)
                ? null : GameBalance.me.GetDataOrNull<CraftDefinition>(craftId);
            if (host == null || actorSteamId == 0UL || operationId == 0UL ||
                recipe == null || recipe.id != craftId ||
                !TavernEventReportPolicy.IsReviewedAutomaticCraft(craftId, recipe.is_auto) ||
                !IsCanonicalEventCraftStation(stationUniqueId) || !TryGetCanonicalBarmen(out WorldGameObject barmen))
                return false;

            return host.TavernSettlements.NoteEventReportWitness(host.TavernSettlements.SessionEpoch, actorSteamId,
                stationUniqueId, barmen.unique_id, craftId, operationId, 1, now);
        }

        /// <summary>The clock shared with host commands and lease expiry; Unity's elapsed-time epoch is not interchangeable.</summary>
        internal static float HostCommandNowSeconds() => SteamP2PManager.HostCommandNowTicks() / 10000000f;

        /// <summary>The opener's own purse, for a cashbox grant (the native window credited the same way). False, with nothing written, for a grant that is not a number.</summary>
        internal static bool CreditCashbox(float amount)
        {
            if (!TavernSettlementAuthority.IsGrantable(amount) || MainGame.me == null || MainGame.me.player == null)
                return false;
            MainGame.me.player.data.AddToParams("money", amount);
            return true;
        }

        /// <summary>
        /// The opener's own purse for an event report grant: the zombie greeter bonus, the rat race double
        /// (read and reset on the opener's own player), then the credit. False, with nothing written, when the
        /// grant or the event is missing. On true it returns the sum before the double and whether the double applied.
        /// </summary>
        internal static bool TryCreditReport(TavernEventDefinition tavernEvent, float grantedAmount, out float sum, out bool doubled)
        {
            sum = 0f;
            doubled = false;
            if (tavernEvent == null || !TavernSettlementAuthority.IsGrantable(grantedAmount) ||
                MainGame.me == null || MainGame.me.player == null)
            {
                return false;
            }

            sum = grantedAmount + (float)Mathf.RoundToInt(MainGame.me.player.GetParam("zombie_greeter_placed", 0f)) * 5f;
            doubled = tavernEvent.id == "rat_race" && MainGame.me.player.GetParamInt("rat_race_double_money") == 1;
            MainGame.me.player.SetParam("rat_race_double_money", 0f);
            MainGame.me.player.data.money += sum * (float)(doubled ? 2 : 1);
            return true;
        }

        /// <summary>The host settles only objects of the players' tavern zone, where the cashbox and the barmen stand.</summary>
        internal static bool IsTavernZoneObject(WorldGameObject wgo)
        {
            WorldZone zone = WorldZone.GetZoneByID("players_tavern", false);
            if (wgo == null || zone == null)
                return false;
            List<WorldGameObject> inZone = zone.GetZoneWGOs();
            return inZone != null && inZone.Contains(wgo);
        }

        /// <summary>The single live cashbox used by the reviewed tavern settlement graph.</summary>
        internal static bool TryGetCanonicalCashbox(out WorldGameObject cashbox)
        {
            cashbox = null;
            WorldZone zone = WorldZone.GetZoneByID("players_tavern", false);
            List<WorldGameObject> inZone = zone == null ? null : zone.GetZoneWGOs();
            if (inZone == null)
                return false;

            foreach (WorldGameObject candidate in inZone)
            {
                if (candidate == null || candidate.obj_id != TavernCashboxObjectId)
                    continue;
                if (cashbox != null)
                    return false;
                cashbox = candidate;
            }

            return cashbox != null && cashbox.unique_id > 0L && cashbox.data != null &&
                ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(cashbox.unique_id, false), cashbox);
        }

        private static bool SettleCashbox(long targetUniqueId, out TavernSettlementReceipt receipt)
        {
            receipt = null;
            WorldGameObject cashbox = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            if (!TryGetCanonicalCashbox(out WorldGameObject canonicalCashbox) ||
                !ReferenceEquals(cashbox, canonicalCashbox) || !IsTavernZoneObject(cashbox))
                return false;

            // Check every item definition before the first write, so a refusal changes nothing.
            var counted = new List<KeyValuePair<string, ItemDefinition>>();
            var counts = new List<int>();
            foreach (string itemName in MainGame.me.save.players_tavern_engine.ITEMS_SELLING_IN_TAVERN)
            {
                int count = cashbox.GetParamInt(itemName.Replace(":", "_"));
                if (count == 0)
                    continue;
                ItemDefinition data = GameBalance.me.GetData<ItemDefinition>(itemName);
                if (data == null)
                    return false;
                counted.Add(new KeyValuePair<string, ItemDefinition>(itemName, data));
                counts.Add(count);
            }

            var labels = new List<string>();
            var values = new List<string>();
            for (int i = 0; i < counted.Count; i++)
            {
                ItemDefinition data = counted[i].Value;
                int paramInt = counts[i];
                string value = paramInt.ToString() + " x " + Trading.FormatMoney(data.base_price * 1f, false, true);
                labels.Add(StarLabel(data));
                values.Add(value);
                cashbox.SetParam(counted[i].Key.Replace(":", "_"), 0f);
            }

            float money = cashbox.data.GetParam("money", 0f);
            cashbox.data.SetParam("money", 0f);
            float bonus = PlayersTavernEngine.CalculateAlcoholSellingBonus(money);
            if (Mathf.Abs(bonus) > 0.01f)
            {
                labels.Add(GJL.L("tavern_upgrade_bonus"));
                values.Add(Trading.FormatMoney(bonus, true, true));
            }

            labels.Add(GJL.L("total_money"));
            values.Add(Trading.FormatMoney(money, true, true));

            float reputation = cashbox.data.GetParam("reputation", 0f);
            cashbox.data.SetParam("reputation", 0f);
            labels.Add(GJL.L("total_reputation"));
            values.Add(ReputationText(reputation));

            receipt = new TavernSettlementReceipt(money, labels.ToArray(), values.ToArray());
            return true;
        }

        private static bool SettleReport(long targetUniqueId, string eventId, out TavernSettlementReceipt receipt)
        {
            receipt = null;
            if (!TryGetCanonicalBarmen(out WorldGameObject barmen) || barmen.unique_id != targetUniqueId ||
                !TavernEventReportPolicy.TryGetCraftId(eventId, out string _))
                return false;
            TavernEventDefinition tavernEvent = GameBalance.me.GetData<TavernEventDefinition>(eventId);
            if (tavernEvent == null || tavernEvent.id != eventId || !MatchesEventType(eventId, tavernEvent.type))
                return false;

            var labels = new List<string>();
            var values = new List<string>();
            int num = Mathf.RoundToInt(tavernEvent.max_food_sold.EvaluateFloat(barmen, MainGame.me.player));
            TavernEventDefinition.TavernEventType type = tavernEvent.type;
            float itemsIncome = 0f;
            float coeffSum = 0f;
            while (num > 0 && barmen.data.inventory.Count != 0)
            {
                Item item = null;
                foreach (Item candidate in barmen.data.inventory)
                {
                    if (((candidate != null) ? candidate.definition : null) != null && candidate.definition.can_insert_into_barmen)
                    {
                        item = candidate;
                        break;
                    }
                }

                if (item == null)
                    break;
                float coeff = item.definition.tavern_event_coeffs[(int)type];
                for (int i = 1; i < barmen.data.inventory.Count; i++)
                {
                    Item other = barmen.data.inventory[i];
                    if (((other != null) ? other.definition : null) != null && other.definition.can_insert_into_barmen &&
                        other.definition.tavern_event_coeffs[(int)type] > coeff)
                    {
                        item = other;
                        coeff = other.definition.tavern_event_coeffs[(int)type];
                    }
                }

                string name = StarLabel(item.definition);
                string price = Trading.FormatMoney(item.definition.base_price * coeff, false, true);
                string mood = (coeff > 0.85f) ? "(:-))" : ((coeff < 0.65f) ? "(:-()" : "(:-|)");
                int sold;
                if (num > item.value)
                {
                    sold = item.value;
                    num -= item.value;
                    barmen.data.RemoveItem(item, 0, null);
                }
                else
                {
                    sold = num;
                    num = 0;
                    barmen.data.RemoveItem(item, sold, null);
                }

                itemsIncome += item.definition.base_price * coeff * (float)sold;
                coeffSum += coeff * (float)sold;
                labels.Add(name);
                values.Add(sold.ToString() + " x " + price + " " + mood);
            }

            string keyName;
            float keyLimit;
            switch (type)
            {
                case TavernEventDefinition.TavernEventType.Aclofest:
                    keyLimit = 60f;
                    keyName = "dlc_stories_good_alcoparty";
                    break;
                case TavernEventDefinition.TavernEventType.Standup:
                    keyLimit = 80f;
                    keyName = "dlc_stories_good_stand_up";
                    break;
                case TavernEventDefinition.TavernEventType.Sharmel_song:
                    keyLimit = 120f;
                    keyName = "dlc_stories_good_sharmel_song";
                    break;
                case TavernEventDefinition.TavernEventType.RatRace:
                    keyLimit = 100f;
                    keyName = "dlc_stories_good_rat_race";
                    break;
                default:
                    return false;
            }

            if (coeffSum > keyLimit)
                MainGame.me.save.quests.CheckKeyQuests(keyName);

            // The host's sum is the items plus the event's fixed income. The greeter bonus belongs to the opener's purse.
            float amount = itemsIncome + tavernEvent.unconditional_income;
            labels.Add(GJL.L("event_income"));
            values.Add(Trading.FormatMoney(tavernEvent.unconditional_income, true, true));
            receipt = new TavernSettlementReceipt(amount, labels.ToArray(), values.ToArray());
            return true;
        }

        private static bool MatchesEventType(string eventId, TavernEventDefinition.TavernEventType type)
        {
            switch (eventId)
            {
                case "alcofest": return type == TavernEventDefinition.TavernEventType.Aclofest;
                case "rat_race": return type == TavernEventDefinition.TavernEventType.RatRace;
                case "sharmel_song": return type == TavernEventDefinition.TavernEventType.Sharmel_song;
                case "stand_up": return type == TavernEventDefinition.TavernEventType.Standup;
                default: return false;
            }
        }

        private static string StarLabel(ItemDefinition data)
        {
            string name = data.GetItemName(true);
            if (data.quality_type == ItemDefinition.QualityType.Stars)
            {
                string suffix = StarSuffix(Mathf.RoundToInt(data.quality));
                if (suffix.Length != 0)
                    name += " " + suffix;
            }

            return name;
        }

        private static string StarSuffix(int stars)
        {
            switch (stars)
            {
                case 1:
                    return "(s1)";
                case 2:
                    return "(s2)";
                case 3:
                    return "(s3)";
                default:
                    return string.Empty;
            }
        }

        private static string ReputationText(float reputation)
        {
            string text = string.Empty;
            if (reputation >= 3f)
            {
                text = "(tavern_reputation) (tavern_reputation) (tavern_reputation)";
            }
            else
            {
                if (reputation > 2f)
                {
                    text += " (tavern_reputation) (tavern_reputation)";
                    reputation -= 2f;
                }
                else if (reputation > 1f)
                {
                    text += " (tavern_reputation)";
                    reputation -= 1f;
                }

                if (reputation > 0f)
                    text = text + " (tavern_reputation)" + Mathf.RoundToInt(reputation * 100f).ToString() + "%";
            }

            return text;
        }
    }

}
