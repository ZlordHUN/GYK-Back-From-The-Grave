using System;
using System.Reflection;
using FlowCanvas;
using FlowCanvas.Nodes;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Notes FG, decisions 77, 96 and 102: the tavern cashbox and the tavern event report are settled by the host
    /// under a lease. A member's native body is held (it does not run, so it credits nothing) until the host
    /// grants the settlement; on the grant the member's own game runs only its own purse part and shows the
    /// result. A refusal changes nothing. The host runs the campaign part once on its own copy and grants the
    /// amount to the opener. The window's lease is held while the window is open, renewed on the vendor's
    /// heartbeat, and given back on hide. The native nodes are <c>typeof(FlowCanvas.Nodes.Flow_OpenTavernCashbox)</c>
    /// and <c>typeof(FlowCanvas.Nodes.Flow_TavernEventReport)</c>; each calls its window's native method, which
    /// the prefixes below hold.
    /// </summary>
    [HarmonyPatch(typeof(PrayReportGUI))]
    internal static class TavernSettlementPatches
    {
        /// <summary>Heartbeat interval for an open window, in seconds; the lease lasts 12 s.</summary>
        private const float RenewIntervalSeconds = 4f;

        private static long heldTarget;
        private static uint heldRevision;
        private static bool heldByHost;
        private static DialogGUI heldGui;
        private static float renewAt;
        private static readonly TavernEventReportGraphTickets eventGraphTickets =
            new TavernEventReportGraphTickets();
        private static CustomFlowScript activeEventReportGraph =>
            TavernEventReportGraphFlowScope.ActiveGraph as CustomFlowScript;

        [HarmonyPatch(typeof(PrayReportGUI), "OpenTavernCashbox")]
        [HarmonyPrefix]
        internal static bool Cashbox_Prefix(PrayReportGUI __instance, WorldGameObject tavern_cashbox)
        {
            if (tavern_cashbox == null)
                return true;
            if (!InSession(out HostCommandClientSender sender, out HostCommandComposition host))
                return true;

            if (sender != null)
                RequestFromMember(__instance, tavern_cashbox.unique_id, TavernSettlementWire.CashboxKind, string.Empty, null);
            else
                HostSettle(__instance, tavern_cashbox.unique_id, TavernSettlementWire.CashboxKind, string.Empty, null, host);
            return false;
        }

        [HarmonyPatch(typeof(TavernEventReportGUI), "OpenPlayersTavernEventResult")]
        [HarmonyPrefix]
        internal static bool Report_Prefix(TavernEventReportGUI __instance, WorldGameObject barmen_wgo, TavernEventDefinition tavern_event)
        {
            if (barmen_wgo == null || tavern_event == null)
                return true;
            if (!InSession(out HostCommandClientSender sender, out HostCommandComposition host))
                return true;

            // A window the wire cannot name is not settled anywhere, so nothing opens and nothing is credited.
            if (!TavernEventReportPolicy.IsSupportedEventId(tavern_event.id))
                return false;

            if (sender != null)
                RequestFromMember(__instance, barmen_wgo.unique_id, TavernSettlementWire.EventReportKind, tavern_event.id, tavern_event);
            else
            {
                CustomFlowScript graph = activeEventReportGraph;
                if (graph == null || !eventGraphTickets.TryTake(graph, graph.script_name, tavern_event.id,
                        barmen_wgo.unique_id, out TavernEventReportGraphClaim claim) ||
                    !CraftSync.TryWitnessTavernEventGraphReport(claim))
                    return false;

                HostSettleEventGraph(__instance, tavern_event, claim, host);
            }
            return false;
        }

        [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript), new[] { typeof(string), typeof(CustomFlowScript.OnFinishedDelegate) })]
        [HarmonyPostfix]
        private static void RunFlowScript_Postfix(string uscript_name, CustomFlowScript __result)
        {
            if (__result == null ||
                !CraftSync.TryCaptureActiveTavernEventGraphClaim(uscript_name,
                    out TavernEventReportGraphClaim claim))
                return;
            if (!eventGraphTickets.Register(__result, __result.script_name, claim))
                CoopMod.Logger.LogWarning("[TavernSettlement] Event graph was not associated with its accepted craft operation.");
        }

        [HarmonyPatch(typeof(FlowNode), nameof(FlowNode.AddFlowInput), new[] { typeof(string), typeof(FlowHandler), typeof(string) })]
        [HarmonyPrefix]
        private static void TavernEventReportNode_Prefix(FlowNode __instance, ref FlowHandler pointer)
        {
            if (!(__instance is Flow_TavernEventReport) || pointer == null)
                return;
            FlowHandler inner = pointer;
            pointer = flow => TavernEventReportGraphFlowScope.Invoke(() =>
            {
                CustomFlowScript graph = __instance.graph?.agent == null
                    ? null : __instance.graph.agent.GetComponent<CustomFlowScript>();
                return graph;
            }, () => inner(flow));
        }

        [HarmonyPatch(typeof(CustomFlowScript), nameof(CustomFlowScript.TerminateMe))]
        [HarmonyPostfix]
        private static void TavernEventGraph_Terminated(CustomFlowScript __instance)
        {
            eventGraphTickets.Remove(__instance);
        }

        [HarmonyPatch(typeof(BaseGUI), "Hide")]
        [HarmonyPostfix]
        internal static void Hide_Postfix(BaseGUI __instance)
        {
            if (heldTarget <= 0L || !ReferenceEquals(__instance, heldGui))
                return;
            EndHeld();
        }

        [HarmonyPatch(typeof(BaseGUI), "Update")]
        [HarmonyPostfix]
        internal static void Update_Postfix(BaseGUI __instance)
        {
            if (heldTarget <= 0L || !ReferenceEquals(__instance, heldGui))
                return;
            if (Time.realtimeSinceStartup < renewAt)
                return;

            renewAt = Time.realtimeSinceStartup + RenewIntervalSeconds;
            if (heldByHost)
            {
                TickHostLease();
                return;
            }

            long target = heldTarget;
            TavernSettlementSend.TrySend(TavernSettlementWire.RenewKind, target, heldRevision, string.Empty, 0UL,
                (code, revision, amount) =>
                {
                    if (code == TavernSettlementWire.GrantedCode && heldTarget == target)
                    {
                        heldRevision = revision;
                        return;
                    }

                    // The lease was lost (expired, released or stale): the window cannot stay open under it.
                    if (heldTarget == target)
                    {
                        DialogGUI gui = heldGui;
                        heldTarget = 0L;
                        heldGui = null;
                        gui?.Hide(false);
                    }
                }, out string _);
        }

        /// <summary>Host-side renewal while its own window is open (the member path renews over the wire).</summary>
        private static void TickHostLease()
        {
            HostCommandComposition host = HostCommandComposition.Current;
            if (heldTarget <= 0L || !heldByHost || host == null)
                return;
            if (!SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
                return;
            TavernSettlementBook book = host.TavernSettlements;
            if (book.Renew(book.SessionEpoch, heldTarget, holder, heldRevision, HostClockSeconds()) != WorkstationLeaseOutcome.Renewed)
            {
                DialogGUI gui = heldGui;
                heldTarget = 0L;
                heldByHost = false;
                heldGui = null;
                gui?.Hide(false);
            }
        }

        private static bool InSession(out HostCommandClientSender sender, out HostCommandComposition host)
        {
            sender = HostCommandClientSender.Current;
            host = HostCommandComposition.Current;
            return sender != null || host != null;
        }

        private static void RequestFromMember(
            DialogGUI gui,
            long targetUniqueId,
            byte kind,
            string eventId,
            TavernEventDefinition tavernEvent)
        {
            // Nothing opens until the host grants. A request that cannot be sent leaves the window closed.
            TavernSettlementSend.TrySend(kind, targetUniqueId, 0U, eventId, TavernSettlementSend.NewNonce(),
                (code, revision, amount) => OnMemberAnswer(gui, targetUniqueId, kind, tavernEvent, code, revision, amount),
                out string _);
        }

        private static void OnMemberAnswer(
            DialogGUI gui,
            long targetUniqueId,
            byte kind,
            TavernEventDefinition tavernEvent,
            byte code,
            uint revision,
            float amount)
        {
            if (code != TavernSettlementWire.GrantedCode)
                return;

            // A late grant for a window that is gone, or a session that ended while the request was in flight,
            // gives the lease back at once and credits nothing. So does a grant the purse cannot take.
            bool report = kind == TavernSettlementWire.EventReportKind;
            if (gui == null || HostCommandClientSender.Current == null || (report && tavernEvent == null))
            {
                GiveBack(targetUniqueId, revision);
                return;
            }

            if (!report)
            {
                if (!TavernSettlementLive.CreditCashbox(amount))
                {
                    GiveBack(targetUniqueId, revision);
                    return;
                }

                Hold(gui, targetUniqueId, revision, false);
                ShowRows(gui, "traiding_report_header", new[] { GJL.L("total_money") },
                    new[] { Trading.FormatMoney(amount, true, true) });
                return;
            }

            // The member's window shows the host's event income and its own purse total; the item rows stay on the host's window.
            if (!TavernSettlementLive.TryCreditReport(tavernEvent, amount, out float sum, out bool doubled))
            {
                GiveBack(targetUniqueId, revision);
                return;
            }

            Hold(gui, targetUniqueId, revision, false);
            ShowRows(gui, tavernEvent.id + "_header",
                new[] { GJL.L("event_income"), GJL.L("total_money") },
                new[]
                {
                    Trading.FormatMoney(tavernEvent.unconditional_income, true, true),
                    TotalText(sum, doubled),
                });
        }

        private static void Hold(DialogGUI gui, long targetUniqueId, uint revision, bool byHost)
        {
            heldTarget = targetUniqueId;
            heldRevision = revision;
            heldByHost = byHost;
            heldGui = gui;
            renewAt = Time.realtimeSinceStartup + RenewIntervalSeconds;
        }

        private static void GiveBack(long targetUniqueId, uint revision)
        {
            TavernSettlementSend.TrySend(TavernSettlementWire.CloseKind, targetUniqueId, revision, string.Empty, 0UL,
                null, out string _);
        }

        private static void HostSettle(
            DialogGUI gui,
            long targetUniqueId,
            byte kind,
            string eventId,
            TavernEventDefinition tavernEvent,
            HostCommandComposition host)
        {
            if (!SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
                return;

            // The host's own window runs the same settle path as a member's, once, and holds the same lease.
            TavernSettlementBook book = host.TavernSettlements;
            if (!TavernSettlementAuthority.TrySettle(book, host.TavernEffects, book.SessionEpoch, holder, kind, targetUniqueId,
                    eventId, TavernSettlementSend.NewNonce(), HostClockSeconds(), out uint revision,
                    out TavernSettlementReceipt receipt))
            {
                return;
            }

            Hold(gui, targetUniqueId, revision, true);
            if (kind == TavernSettlementWire.CashboxKind)
            {
                TavernSettlementLive.CreditCashbox(receipt.Amount);
                ShowRows(gui, "traiding_report_header", receipt.Labels, receipt.Values);
                return;
            }

            TavernSettlementLive.TryCreditReport(tavernEvent, receipt.Amount, out float sum, out bool doubled);
            string[] labels = Append(receipt.Labels, GJL.L("total_money"));
            string[] values = Append(receipt.Values, TotalText(sum, doubled));
            ShowRows(gui, tavernEvent.id + "_header", labels, values);
        }

        private static void HostSettleEventGraph(DialogGUI gui, TavernEventDefinition tavernEvent,
            TavernEventReportGraphClaim claim, HostCommandComposition host)
        {
            if (host == null || claim == null || tavernEvent == null || tavernEvent.id != claim.EventId ||
                !host.Heads.IsAdmittedActor(claim.ActorSteamId) ||
                !SteamIdCharacterResolver.TryResolveWorkstationHolder(claim.ActorSteamId, out WorkstationHolder holder) ||
                holder.ActorSteamId != claim.ActorSteamId)
                return;

            TavernSettlementBook book = host.TavernSettlements;
            if (claim.ActorSteamId != SteamIdCharacterResolver.LocalSteamId &&
                !book.CanStoreEventReportGrant(claim.ActorSteamId, claim.StationUniqueId, claim.OperationId))
                return;
            ulong actorCharacterRevision = 0UL;
            if (claim.ActorSteamId != SteamIdCharacterResolver.LocalSteamId &&
                !host.Heads.TryGetHeads(claim.ActorSteamId, out ulong _, out actorCharacterRevision))
                return;
            if (!TavernSettlementAuthority.TrySettle(book, host.TavernEffects, book.SessionEpoch, holder,
                    TavernSettlementWire.EventReportKind, claim.TargetUniqueId, claim.EventId, claim.OperationId,
                    HostClockSeconds(), out uint revision, out TavernSettlementReceipt receipt,
                    requireEventReportWitness: true, expectedCraftStationUniqueId: claim.StationUniqueId,
                    expectedOperationId: claim.OperationId,
                    receiptNamespace: TavernSettlementReceiptNamespace.NativeEventGraph))
                return;

            if (claim.ActorSteamId == SteamIdCharacterResolver.LocalSteamId)
            {
                if (!TavernSettlementLive.TryCreditReport(tavernEvent, receipt.Amount, out float sum, out bool doubled))
                {
                    book.Close(book.SessionEpoch, claim.TargetUniqueId, holder, revision, HostClockSeconds());
                    return;
                }
                Hold(gui, claim.TargetUniqueId, revision, true);
                ShowRows(gui, tavernEvent.id + "_header",
                    Append(receipt.Labels, GJL.L("total_money")),
                    Append(receipt.Values, TotalText(sum, doubled)));
                return;
            }

            // A guest grant stays in the host's session book until the member confirms applying it. The reliable notice is
            // retried while that actor remains admitted; no host-side send result is treated as proof of personal credit.
            if (!TavernEventReportGrantHost.StoreAndSend(claim, revision, receipt.Amount, holder,
                    actorCharacterRevision))
                CoopMod.Logger.LogWarning("[TavernSettlement] Event report settled and retained as a pending guest grant; delivery awaits a valid host-to-member acknowledgment.");
        }

        /// <summary>Credits and presents a host graph grant on the addressed member's own game.</summary>
        internal static void ShowHostGraphReportToMember(long targetUniqueId, uint revision,
            TavernEventDefinition tavernEvent, float sum, bool doubled)
        {
            TavernEventReportGUI gui = GUIElements.me == null ? null : GUIElements.me.tavern_event_report;
            if (gui == null)
                return;
            Hold(gui, targetUniqueId, revision, false);
            ShowRows(gui, tavernEvent.id + "_header",
                new[] { GJL.L("event_income"), GJL.L("total_money") },
                new[]
                {
                    Trading.FormatMoney(tavernEvent.unconditional_income, true, true),
                    TotalText(sum, doubled),
                });
        }

        private static string TotalText(float sum, bool doubled)
        {
            string text = Trading.FormatMoney(sum, true, true);
            return string.IsNullOrEmpty(text + (doubled ? " x2" : string.Empty)) ? "-" : text;
        }

        private static string[] Append(string[] rows, string last)
        {
            var result = new string[rows.Length + 1];
            Array.Copy(rows, result, rows.Length);
            result[rows.Length] = last;
            return result;
        }

        /// <summary>Opens the window's header and draws each row, as the native window does after its own campaign part.</summary>
        private static void ShowRows(DialogGUI gui, string header, string[] labels, string[] values)
        {
            gui.OpenOK(header, null, "", false, "");
            MethodInfo draw = AccessTools.Method(gui.GetType(), "DrawResultRow", new[] { typeof(string), typeof(string) });
            if (draw == null)
                return;
            PrayReportItemGUI prefab = gui is PrayReportGUI pray ? pray.row_prefab : ((TavernEventReportGUI)gui).row_prefab;
            UITableOrGrid table = gui is PrayReportGUI prayTable ? prayTable.rows_table : ((TavernEventReportGUI)gui).rows_table;
            prefab.gameObject.SetActive(false);
            table.DestroyChildren<PrayReportItemGUI>(new PrayReportItemGUI[] { prefab });
            for (int i = 0; i < labels.Length; i++)
                draw.Invoke(gui, new object[] { labels[i], values[i] });
            table.Reposition();
        }

        /// <summary>The window's lease ends: the host gives its own back, a member sends its close.</summary>
        private static void EndHeld()
        {
            long target = heldTarget;
            uint revision = heldRevision;
            bool byHost = heldByHost;
            heldTarget = 0L;
            heldRevision = 0U;
            heldByHost = false;
            heldGui = null;
            if (target <= 0L)
                return;

            if (byHost)
            {
                HostCommandComposition host = HostCommandComposition.Current;
                if (host != null &&
                    SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
                {
                    host.TavernSettlements.Close(host.TavernSettlements.SessionEpoch, target, holder, revision, HostClockSeconds());
                }

                return;
            }

            TavernSettlementSend.TrySend(TavernSettlementWire.CloseKind, target, revision, string.Empty, 0UL, null, out string _);
        }

        private static float HostClockSeconds()
        {
            return SteamP2PManager.HostCommandNowTicks() / 10000000f;
        }
    }
}
