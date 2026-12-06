using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Decision 77: one trader per NPC vendor. A member's opening of a vendor's trade window
    /// is held until the host grants the vendor's lease; on the grant the native window opens
    /// once (hold and replay), and on a refusal nothing opens, a busy notice shows, and the
    /// window's on-hide runs so the script flow stays consistent. The window's close, or a
    /// lost renewal, ends the lease. The host takes the same lease locally for its own trade.
    /// Player-to-player trade does not use VendorGUI.Open and is not touched here.
    /// </summary>
    [HarmonyPatch(typeof(VendorGUI))]
    internal static class VendorTradePatches
    {
        /// <summary>Heartbeat interval for an open window, in seconds; the lease lasts 12 s.</summary>
        private const float RenewIntervalSeconds = 4f;
        private const int MaxNativeOfferItemNodes = 512;
        // Item.OnBeforeSerialize keeps child item data through depth 3; depth-4 items are representable
        // only as leaves because their nested payload is dropped by the native callback.
        private const int MaxNativeItemDepth = 4;
        private static readonly VendorTradeOfferCommitGate offerCommitGate =
            new VendorTradeOfferCommitGate();

        private static bool replayPermit;
        private static long heldVendor;
        private static WorldGameObject heldVendorObject;
        private static VendorGUI heldGui;
        private static HostCommandClientSender heldClientSender;
        private static SteamP2PManager heldTransport;
        private static ActorOperationSessionBinding heldSession;
        private static HostCommandComposition heldHostComposition;
        private static ulong nextLeaseGeneration;
        private static ulong heldLeaseGeneration;
        private static ulong nextOpenRequestId;
        private static ulong pendingOpenRequestId;
        private static long pendingOpenVendor;
        private static VendorGUI pendingOpenGui;
        private static HostCommandClientSender pendingOpenSender;
        private static SteamP2PManager pendingOpenTransport;
        private static ActorOperationSessionBinding pendingOpenSession;
        private static uint heldRevision;
        private static bool heldByHost;
        private static float renewAt;
        private static float leaseExpiresAt;
        // The sale of the confirmation press that waits for the host's decision. Zero when none waits.
        private static ulong pendingSaleRequestId;
        private static VendorGUI pendingSaleGui;
        private static ulong pendingSaleGeneration;
        private static uint pendingSaleSerial;
        private static readonly ItemReferenceComparer itemReferenceComparer = new ItemReferenceComparer();
        private const int MaxNativeRootReferences = 1024;

        [HarmonyPatch(typeof(VendorGUI), "Open")]
        [HarmonyPrefix]
        internal static bool Open_Prefix(VendorGUI __instance, WorldGameObject vendor_obj, GJCommons.VoidDelegate on_hide)
        {
            if (replayPermit)
            {
                replayPermit = false;
                return true;
            }

            if (vendor_obj == null || vendor_obj.unique_id <= 0L)
                return true;

            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender != null && !sender.IsClosed)
            {
                if (!TryCaptureMemberSession(sender, out SteamP2PManager transport,
                    out ActorOperationSessionBinding session))
                {
                    Refuse(vendor_obj, on_hide);
                    return false;
                }

                // A repeated native open for the same pending window must not create two grants whose
                // callbacks can race. A different target supersedes the old callback by request identity.
                if (pendingOpenRequestId != 0UL && pendingOpenVendor == vendor_obj.unique_id &&
                    ReferenceEquals(pendingOpenGui, __instance) && ReferenceEquals(pendingOpenSender, sender) &&
                    ReferenceEquals(pendingOpenTransport, transport) && ReferenceEquals(pendingOpenSession, session))
                    return false;

                // A member asks the host first. The window stays closed until the grant.
                long vendorId = vendor_obj.unique_id;
                ulong requestId = NextOpenRequestId();
                pendingOpenRequestId = requestId;
                pendingOpenVendor = vendorId;
                pendingOpenGui = __instance;
                pendingOpenSender = sender;
                pendingOpenTransport = transport;
                pendingOpenSession = session;
                if (!WorkstationLeasePolicy.TryGetSendBoundedDeadline(
                    Time.realtimeSinceStartup, out float deadlineAtSend))
                {
                    ClearPendingOpen();
                    Refuse(vendor_obj, on_hide);
                    return false;
                }
                bool sent = VendorTradeLeaseSend.TrySend(VendorTradeLeaseWire.OpenKind, vendorId, 0U,
                    (code, revision) => OnMemberOpenAnswer(__instance, vendor_obj, on_hide, vendorId,
                        requestId, deadlineAtSend, sender, transport, session, code, revision),
                    out string _);
                if (!sent)
                {
                    if (pendingOpenRequestId == requestId)
                        ClearPendingOpen();
                    Refuse(vendor_obj, on_hide);
                }
                return false;
            }

            HostCommandComposition host = HostCommandComposition.Current;
            if (host == null)
            {
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
                {
                    Refuse(vendor_obj, on_hide);
                    return false;
                }
                return true;
            }
            if (!IsHostCompositionCurrent(host))
            {
                Refuse(vendor_obj, on_hide);
                return false;
            }

            // The host lends its own vendor through the same book, so a member and the host cannot trade at once.
            if (!SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
            {
                Refuse(vendor_obj, on_hide);
                return false;
            }

            VendorTradeLeaseBook book = host.VendorLeases;
            WorkstationLeaseOutcome outcome = book.Open(book.SessionEpoch, vendor_obj.unique_id, holder,
                HostClockSeconds(), out uint revision);
            if (outcome != WorkstationLeaseOutcome.Granted && outcome != WorkstationLeaseOutcome.Renewed)
            {
                Refuse(vendor_obj, on_hide);
                return false;
            }

            BeginHeldWindow(__instance, vendor_obj, revision, byHost: true,
                memberExpiryAtSend: 0f, clientSender: null, transport: null, session: null, host: host);
            return true;
        }

        [HarmonyPatch(typeof(VendorGUI), "Hide")]
        [HarmonyPrefix]
        internal static void Hide_Prefix(VendorGUI __instance, out ulong __state)
        {
            __state = heldVendor > 0L && ReferenceEquals(__instance, heldGui) ? heldLeaseGeneration : 0UL;
        }

        [HarmonyPatch(typeof(VendorGUI), "Hide")]
        [HarmonyPostfix]
        internal static void Hide_Postfix(VendorGUI __instance, ulong __state)
        {
            if (__state != 0UL && __state == heldLeaseGeneration && ReferenceEquals(__instance, heldGui))
                EndHeld(__state);
        }

        [HarmonyPatch(typeof(BaseGUI), "Update")]
        [HarmonyPostfix]
        internal static void Update_Postfix(BaseGUI __instance)
        {
            if (heldVendor <= 0L || !ReferenceEquals(__instance, GUIElements.me?.vendor))
                return;
            if (!IsHeldVendorCurrent() || !WorkstationLeasePolicy.IsBeforeDeadline(CurrentLeaseClock(), leaseExpiresAt))
            {
                LoseHeldWindow(heldGui, DescribeLostHeldWindow());
                return;
            }
            if (Time.realtimeSinceStartup < renewAt)
                return;

            renewAt = Time.realtimeSinceStartup + RenewIntervalSeconds;
            if (heldByHost)
            {
                TickHostLease();
                return;
            }

            long vendorId = heldVendor;
            uint revisionAtSend = heldRevision;
            ulong generationAtSend = heldLeaseGeneration;
            VendorGUI guiAtSend = heldGui;
            HostCommandClientSender senderAtSend = heldClientSender;
            SteamP2PManager transportAtSend = heldTransport;
            ActorOperationSessionBinding sessionAtSend = heldSession;
            if (!WorkstationLeasePolicy.TryGetSendBoundedDeadline(
                Time.realtimeSinceStartup, out float deadlineAtSend))
            {
                LoseHeldWindow(guiAtSend, "no renewal deadline could be set");
                return;
            }
            bool sent = VendorTradeLeaseSend.TrySend(VendorTradeLeaseWire.RenewKind, vendorId, revisionAtSend,
                (code, revision) =>
                {
                    if (code == VendorTradeLeaseWire.HeldCode && heldVendor == vendorId &&
                        heldLeaseGeneration == generationAtSend && ReferenceEquals(heldGui, guiAtSend) &&
                        heldRevision == revisionAtSend && IsHeldVendorCurrent() &&
                        MemberSessionIsCurrent(senderAtSend, transportAtSend, sessionAtSend) &&
                        WorkstationLeasePolicy.IsBeforeDeadline(Time.realtimeSinceStartup, deadlineAtSend))
                    {
                        heldRevision = revision;
                        leaseExpiresAt = Mathf.Max(leaseExpiresAt, deadlineAtSend);
                        return;
                    }

                    // The lease was lost (expired, released or stale): the window cannot stay open under it.
                    if (heldVendor == vendorId && heldLeaseGeneration == generationAtSend &&
                        heldRevision == revisionAtSend && ReferenceEquals(heldGui, guiAtSend))
                        LoseHeldWindow(guiAtSend, $"the host did not renew the lease (answer {code})");
                }, out string _);
            if (!sent)
                LoseHeldWindow(guiAtSend, "the lease renewal could not be sent");
        }

        /// <summary>
        /// A native NPC trade mutates inventory and vendor stock inside FinishOffer. Revalidate the host's
        /// exact live lease there. A member asks the host to decide the exact sale under that lease and replays
        /// this one call only after the host grants that sale for the same vendor, revision and offer, while
        /// the request-send-bounded deadline is still live. A lease renewal alone never commits a purchase.
        /// </summary>
        [HarmonyPatch(typeof(VendorGUI), nameof(VendorGUI.FinishOffer))]
        [HarmonyPrefix]
        internal static bool FinishOffer_Prefix(VendorGUI __instance)
        {
            if (ReferenceEquals(__instance, heldGui) &&
                offerCommitGate.TryConsumePermit(__instance, heldVendor, heldLeaseGeneration,
                    heldRevision, CaptureOfferFingerprint(__instance)))
                return true;

            // Freeze the exact offer while its lease renewal is unresolved. This also suppresses
            // repeated key/button callbacks; only the matching one-shot permit can re-enter.
            if (offerCommitGate.IsWaitingFor(__instance))
                return false;

            // The player-to-player trade screen reuses VendorGUI but owns a separate transaction lane.
            if (PlayerTradeManager.Instance?.OwnsGui(__instance) == true)
                return true;

            HostCommandClientSender currentSender = HostCommandClientSender.Current;
            bool multiplayerRouteActive = HostCommandComposition.Current != null ||
                (currentSender != null && !currentSender.IsClosed) ||
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            if (multiplayerRouteActive && ReferenceEquals(__instance, GUIElements.me?.vendor) &&
                (heldVendor <= 0L || !ReferenceEquals(__instance, heldGui)))
                return false;

            if (heldVendor <= 0L || !ReferenceEquals(__instance, heldGui))
                return true;

            if (!IsHeldVendorCurrent() || !WorkstationLeasePolicy.IsBeforeDeadline(CurrentLeaseClock(), leaseExpiresAt))
            {
                LoseHeldWindow(__instance, "at the trade: " + DescribeLostHeldWindow());
                return false;
            }

            if (heldByHost)
            {
                if (IsHostLeaseCurrent())
                    return true;
                LoseHeldWindow(__instance, "at the trade: " + DescribeLostHeldWindow());
                return false;
            }

            long vendorId = heldVendor;
            uint revisionAtSend = heldRevision;
            ulong generationAtSend = heldLeaseGeneration;
            string offerFingerprint = CaptureOfferFingerprint(__instance);
            // The host decides the sale from the frozen offer's digest, its native total and the purchased bag.
            if (string.IsNullOrEmpty(offerFingerprint) ||
                !TryDescribeSale(__instance, offerFingerprint, out VendorSaleOffer sale))
                return false;
            uint saleSerial = NextSaleSerial();
            HostCommandClientSender senderAtSend = heldClientSender;
            SteamP2PManager transportAtSend = heldTransport;
            ActorOperationSessionBinding sessionAtSend = heldSession;
            if (!WorkstationLeasePolicy.TryGetSendBoundedDeadline(
                Time.realtimeSinceStartup, out float deadlineAtSend))
            {
                LoseHeldWindow(__instance, "no sale deadline could be set");
                return false;
            }
            if (!offerCommitGate.TryBegin(__instance, vendorId, generationAtSend,
                revisionAtSend, offerFingerprint, Time.realtimeSinceStartup,
                deadlineAtSend, out ulong finishRequestId))
                return false;
            pendingSaleRequestId = finishRequestId;
            pendingSaleGui = __instance;
            pendingSaleGeneration = generationAtSend;
            pendingSaleSerial = saleSerial;

            bool sent = VendorTradeLeaseSend.TrySendSale(vendorId, revisionAtSend, saleSerial, sale,
                (code, revision) =>
                {
                    // A delivery for a request that already ended, a duplicate answer included, authorizes nothing.
                    if (pendingSaleRequestId != finishRequestId)
                        return;
                    bool sameHeldLease = heldVendor == vendorId &&
                        heldLeaseGeneration == generationAtSend && heldRevision == revisionAtSend &&
                        ReferenceEquals(heldGui, __instance);
                    // Only the host's decision of this exact sale commits. Held means the lease alone.
                    bool accepted = code == VendorTradeLeaseWire.SaleGrantedCode &&
                        revision == revisionAtSend && sameHeldLease && IsHeldVendorCurrent() &&
                        MemberSessionIsCurrent(senderAtSend, transportAtSend, sessionAtSend) &&
                        WorkstationLeasePolicy.IsBeforeDeadline(Time.realtimeSinceStartup, deadlineAtSend);
                    string currentFingerprint = CaptureOfferFingerprint(__instance);
                    bool commitGranted = offerCommitGate.TryComplete(finishRequestId, accepted,
                        __instance, vendorId, generationAtSend, revisionAtSend,
                        currentFingerprint, Time.realtimeSinceStartup);
                    ClearPendingSale(finishRequestId);
                    if (!accepted)
                    {
                        // A grant the member cannot use (a late answer, a lost lease or session) is
                        // given back while the member's own session still stands.
                        if (code == VendorTradeLeaseWire.SaleGrantedCode)
                            CancelSale(senderAtSend, transportAtSend, sessionAtSend, vendorId, revisionAtSend, saleSerial);
                        if (sameHeldLease)
                            LoseHeldWindow(__instance, $"the host did not grant the sale (answer {code})");
                        return;
                    }

                    heldRevision = revision;
                    leaseExpiresAt = Mathf.Max(leaseExpiresAt, deadlineAtSend);
                    if (commitGranted)
                    {
                        RunNativeSale(__instance, sale, saleSerial, sessionAtSend);
                        return;
                    }

                    // The grant cannot be used: the offer, the window or the deadline changed.
                    // Give the sale back now, so the host refunds its reservation at once.
                    CancelSale(senderAtSend, transportAtSend, sessionAtSend, vendorId, revisionAtSend, saleSerial);
                }, out string _);
            if (!sent)
            {
                offerCommitGate.TryComplete(finishRequestId, false, __instance,
                    vendorId, generationAtSend, revisionAtSend, offerFingerprint,
                    Time.realtimeSinceStartup);
                ClearPendingSale(finishRequestId);
                LoseHeldWindow(__instance, "the sale request could not be sent");
            }
            return false;
        }

        /// <summary>
        /// The one native commit the host decided. The payer's root lists are pinned around it;
        /// afterwards the one bag object the game created for the purchased bag is reported to
        /// the inventory sync as this sale's insertion witness.
        /// </summary>
        private static void RunNativeSale(
            VendorGUI gui, VendorSaleOffer sale, uint saleSerial, ActorOperationSessionBinding session)
        {
            WorldGameObject player = sale.CreditsBag ? MainGame.me?.player : null;
            Item playerData = player?.data;
            List<Item> primaryBefore = playerData?.inventory;
            List<Item> secondaryBefore = playerData?.secondary_inventory;
            Item[] primaryReferences = CaptureRootReferences(primaryBefore);
            Item[] secondaryReferences = CaptureRootReferences(secondaryBefore);

            gui.FinishOffer();

            // The lists themselves must be the ones that were pinned: a replaced list is not read.
            if (!sale.CreditsBag || session == null ||
                !ReferenceEquals(playerData?.inventory, primaryBefore) ||
                !ReferenceEquals(playerData?.secondary_inventory, secondaryBefore) ||
                !TryFindInsertedBag(primaryBefore, primaryReferences, secondaryBefore, secondaryReferences,
                    sale.PurchasedItemId, out Item bag, out bool rootSecondary, out ushort rootIndex))
                return;
            string witnessId = VendorSaleRules.FormatWitnessId(session.LocalActorSteamId, saleSerial);
            if (witnessId != null)
                InventorySync.TryRecordLocalVendorSaleBag(session, witnessId, player, playerData, bag,
                    rootSecondary, rootIndex);
        }

        /// <summary>
        /// The game copies a purchased item into a new object (Item.AddItem), so the bag that reached
        /// the payer's inventory is a root reference that was not there before. Exactly one new root
        /// in exactly one list, an empty bag of the purchased id, identifies it; anything else is
        /// ambiguous and reports nothing.
        /// </summary>
        private static bool TryFindInsertedBag(
            List<Item> primary, Item[] primaryReferences, List<Item> secondary, Item[] secondaryReferences,
            string purchasedId, out Item bag, out bool rootSecondary, out ushort rootIndex)
        {
            bag = null;
            rootSecondary = false;
            rootIndex = 0;
            if (!TryFindSingleNewRoot(primary, primaryReferences, out Item primaryAdded, out ushort primaryIndex) ||
                !TryFindSingleNewRoot(secondary, secondaryReferences, out Item secondaryAdded, out ushort secondaryIndex) ||
                (primaryAdded == null) == (secondaryAdded == null))
                return false;
            bag = primaryAdded ?? secondaryAdded;
            rootSecondary = secondaryAdded != null;
            rootIndex = secondaryAdded != null ? secondaryIndex : primaryIndex;
            return bag.value == 1 && string.Equals(bag.id, purchasedId, StringComparison.Ordinal) &&
                DropPlacementPolicy.IsEmptyNativeBag(bag);
        }

        /// <summary>
        /// The one root the native commit added, or null when it added none. False when the list
        /// cannot be read, or when the commit added more than one root.
        /// </summary>
        private static bool TryFindSingleNewRoot(List<Item> roots, Item[] referencesBefore,
            out Item added, out ushort index)
        {
            added = null;
            index = 0;
            if (roots == null || referencesBefore == null || roots.Count > ushort.MaxValue)
                return false;
            var before = new HashSet<Item>(referencesBefore, itemReferenceComparer);
            if (before.Count != referencesBefore.Length)
                return false;
            for (int i = 0; i < roots.Count; i++)
            {
                Item candidate = roots[i];
                if (candidate == null || before.Contains(candidate))
                    continue;
                // A second new root cannot be told from the purchased bag.
                if (added != null)
                    return false;
                added = candidate;
                index = (ushort)i;
            }
            return true;
        }

        private static Item[] CaptureRootReferences(List<Item> roots)
        {
            if (roots == null || roots.Count > MaxNativeRootReferences)
                return null;
            var copy = new Item[roots.Count];
            for (int i = 0; i < roots.Count; i++)
            {
                copy[i] = roots[i];
                for (int previous = 0; previous < i; previous++)
                    if (ReferenceEquals(copy[previous], copy[i]))
                        return null;
            }
            return copy;
        }

        /// <summary>
        /// The exact sale the host is asked to decide: the digest of the frozen offer fingerprint,
        /// the native total, and the one purchased bag a credit may be tied to. An offer of exactly
        /// one bag names it; any other offer is decided as well and credits no bag.
        /// </summary>
        private static bool TryDescribeSale(VendorGUI gui, string offerFingerprint, out VendorSaleOffer sale)
        {
            sale = null;
            List<Item> purchased = gui?.trading?.trader?.cur_offer?.inventory;
            if (purchased == null)
                return false;
            float total = gui.trading.GetTotalBalance();
            if (!WorkstationLeasePolicy.IsFinite(total))
                return false;
            sale = new VendorSaleOffer { Digest = VendorSaleOffer.DigestOf(offerFingerprint), Total = total };
            if (purchased.Count == 1 && purchased[0].value == 1 && purchased[0].is_bag &&
                VendorSaleRules.IsItemId(purchased[0].id))
                sale.PurchasedItemId = purchased[0].id;
            return sale.IsValid;
        }

        /// <summary>
        /// A fresh serial for one confirmation press, drawn at random from the sale half of the
        /// range: a member that restarts never draws the serial of a sale the host still holds.
        /// </summary>
        private static uint NextSaleSerial()
        {
            byte[] bytes = Guid.NewGuid().ToByteArray();
            uint random = (uint)(bytes[0] | bytes[1] << 8 | bytes[2] << 16);
            return VendorSaleRules.SaleSerialFloor | (random & 0x7FFFFFFFU);
        }

        /// <summary>Tells the host the granted sale will not run, so it refunds the reservation now.</summary>
        private static void CancelSale(
            HostCommandClientSender sender, SteamP2PManager transport, ActorOperationSessionBinding session,
            long vendorId, uint revision, uint saleSerial)
        {
            if (saleSerial != 0U && MemberSessionIsCurrent(sender, transport, session))
                VendorTradeLeaseSend.TrySendSaleCancel(vendorId, revision, saleSerial, null, out string _);
        }

        private static void ClearPendingSale(ulong requestId)
        {
            if (pendingSaleRequestId != requestId)
                return;
            pendingSaleRequestId = 0UL;
            pendingSaleGui = null;
            pendingSaleGeneration = 0UL;
            pendingSaleSerial = 0U;
        }

        [HarmonyPatch(typeof(VendorGUI), "MoveItem")]
        [HarmonyPrefix]
        internal static bool MoveItem_Prefix(VendorGUI __instance)
        {
            return !offerCommitGate.IsWaitingFor(__instance);
        }

        /// <summary>Host-side renewal while its own window is open (the member path renews over the wire).</summary>
        internal static void TickHostLease()
        {
            HostCommandComposition host = heldHostComposition;
            if (heldVendor <= 0L || !heldByHost || host == null)
                return;
            if (!SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
                return;
            VendorTradeLeaseBook book = host.VendorLeases;
            WorkstationLeaseOutcome renewal =
                book.Renew(book.SessionEpoch, heldVendor, holder, heldRevision, HostClockSeconds());
            if (renewal != WorkstationLeaseOutcome.Renewed)
            {
                LoseHeldWindow(heldGui, $"the host's own lease renewal was refused ({renewal})");
                return;
            }

            leaseExpiresAt = HostClockSeconds() + WorkstationLeasePolicy.LeaseSeconds;
        }

        private static void OnMemberOpenAnswer(
            VendorGUI gui,
            WorldGameObject vendor,
            GJCommons.VoidDelegate onHide,
            long vendorId,
            ulong requestId,
            float deadlineAtSend,
            HostCommandClientSender sender,
            SteamP2PManager transport,
            ActorOperationSessionBinding session,
            byte code,
            uint revision)
        {
            bool currentRequest = pendingOpenRequestId == requestId && pendingOpenVendor == vendorId &&
                ReferenceEquals(pendingOpenGui, gui);
            if (!currentRequest)
            {
                CloseStaleOpenGrant(vendorId, revision, sender, transport, session);
                return;
            }
            ClearPendingOpen();

            if (code != VendorTradeLeaseWire.HeldCode)
            {
                Refuse(vendor, onHide);
                return;
            }

            // A late grant for a window that is gone (the vendor is gone, or the session ended while the
            // request was in flight) must not leave the vendor held: give it back at once.
            if (vendor == null || vendor.unique_id != vendorId ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(vendorId, false), vendor) ||
                !WorkstationLeasePolicy.IsBeforeDeadline(Time.realtimeSinceStartup, deadlineAtSend) ||
                !MemberSessionIsCurrent(sender, transport, session))
            {
                CloseStaleOpenGrant(vendorId, revision, sender, transport, session);
                Refuse(vendor, onHide);
                return;
            }

            if (heldVendor > 0L)
            {
                CloseStaleOpenGrant(vendorId, revision, sender, transport, session);
                Refuse(vendor, onHide);
                return;
            }

            BeginHeldWindow(gui, vendor, revision, byHost: false, deadlineAtSend,
                sender, transport, session, host: null);
            renewAt = Time.realtimeSinceStartup + RenewIntervalSeconds;
            replayPermit = true;
            gui.Open(vendor, onHide);
        }

        private static void EndHeld(ulong expectedGeneration = 0UL)
        {
            if (expectedGeneration != 0UL && expectedGeneration != heldLeaseGeneration)
                return;
            long vendorId = heldVendor;
            uint revision = heldRevision;
            bool byHost = heldByHost;
            HostCommandClientSender sender = heldClientSender;
            SteamP2PManager transport = heldTransport;
            ActorOperationSessionBinding session = heldSession;
            HostCommandComposition hostAtOpen = heldHostComposition;
            VendorGUI guiAtClose = heldGui;
            ulong generationAtClose = heldLeaseGeneration;
            // A sale still waiting for its host's decision can no longer run: say so now, so the host
            // refunds that reservation at once instead of at the end of its lifetime.
            uint saleSerialAtClose = pendingSaleSerial;
            bool saleWasWaiting = pendingSaleRequestId != 0UL && ReferenceEquals(pendingSaleGui, guiAtClose) &&
                pendingSaleGeneration == generationAtClose;
            offerCommitGate.Cancel(guiAtClose, generationAtClose);
            if (saleWasWaiting)
                ClearPendingSale(pendingSaleRequestId);
            heldVendor = 0L;
            heldVendorObject = null;
            heldGui = null;
            heldClientSender = null;
            heldTransport = null;
            heldSession = null;
            heldHostComposition = null;
            heldLeaseGeneration = 0UL;
            heldRevision = 0U;
            heldByHost = false;
            leaseExpiresAt = 0f;
            if (byHost)
            {
                if (IsHostCompositionCurrent(hostAtOpen) &&
                    SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId, out WorkstationHolder holder))
                {
                    hostAtOpen.VendorLeases.Close(hostAtOpen.VendorLeases.SessionEpoch, vendorId, holder, revision, HostClockSeconds());
                }

                return;
            }

            if (MemberSessionIsCurrent(sender, transport, session))
            {
                if (saleWasWaiting)
                    VendorTradeLeaseSend.TrySendSaleCancel(vendorId, revision, saleSerialAtClose, null, out string _);
                VendorTradeLeaseSend.TrySend(VendorTradeLeaseWire.CloseKind, vendorId, revision, null, out string _);
            }
        }

        private static void Refuse(WorldGameObject vendor, GJCommons.VoidDelegate onHide)
        {
            ShowBusyNotice(vendor);
            onHide?.Invoke();
        }

        private static bool IsHeldVendorCurrent()
        {
            if (heldVendor <= 0L || heldVendorObject == null || heldVendorObject.unique_id != heldVendor ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(heldVendor, false), heldVendorObject))
                return false;
            if (heldByHost)
                return ReferenceEquals(HostCommandComposition.Current, heldHostComposition) && IsHostLeaseCurrent();
            return MemberSessionIsCurrent(heldClientSender, heldTransport, heldSession);
        }

        private static float CurrentLeaseClock() => heldByHost
            ? HostClockSeconds()
            : Time.realtimeSinceStartup;

        private static bool IsHostLeaseCurrent()
        {
            HostCommandComposition host = heldHostComposition;
            return heldByHost && host != null && IsHostCompositionCurrent(host) &&
                SteamIdCharacterResolver.TryResolveWorkstationHolder(SteamIdCharacterResolver.LocalSteamId,
                    out WorkstationHolder holder) &&
                host.VendorLeases.IsHeldBy(host.VendorLeases.SessionEpoch, heldVendor, holder, heldRevision,
                    HostClockSeconds());
        }

        private static bool IsHostCompositionCurrent(HostCommandComposition host)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            return host != null && ReferenceEquals(HostCommandComposition.Current, host) &&
                OnlineCoopManager.Instance?.IsHost == true && transport != null &&
                transport.TryGetSessionEpoch(out ulong epoch) && epoch != 0UL &&
                epoch == host.VendorLeases.SessionEpoch &&
                SteamIdCharacterResolver.LocalSteamId == SteamUser.GetSteamID().m_SteamID;
        }

        // A lost lease closes the window without the player asking, so every close says why.
        private static void LoseHeldWindow(VendorGUI gui, string reason)
        {
            if (heldVendor <= 0L)
                return;
            long vendorId = heldVendor;
            EndHeld(heldLeaseGeneration);
            CoopMod.Logger.LogInfo($"[VendorTrade] Closed the trade window with vendor {vendorId}: {reason}");
            gui?.Hide(false);
        }

        // Names the first check of IsHeldVendorCurrent or the lease clock that no longer holds.
        private static string DescribeLostHeldWindow()
        {
            if (heldVendorObject == null || heldVendorObject.unique_id != heldVendor)
                return "the vendor object is gone";
            if (!ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(heldVendor, false), heldVendorObject))
                return "the vendor's world object was replaced";
            if (heldByHost && !ReferenceEquals(HostCommandComposition.Current, heldHostComposition))
                return "the host session changed";
            if (heldByHost && !IsHostCompositionCurrent(heldHostComposition))
                return "the host session is no longer current";
            if (heldByHost && !IsHostLeaseCurrent())
                return "the host's own lease on this vendor is no longer held";
            if (!heldByHost && !MemberSessionIsCurrent(heldClientSender, heldTransport, heldSession))
                return "this player's session changed";
            float now = CurrentLeaseClock();
            if (!WorkstationLeasePolicy.IsBeforeDeadline(now, leaseExpiresAt))
                return $"the lease ran out ({now - leaseExpiresAt:F1} s ago)";
            return "the lease check failed";
        }

        private static void BeginHeldWindow(VendorGUI gui, WorldGameObject vendor, uint revision, bool byHost,
            float memberExpiryAtSend, HostCommandClientSender clientSender, SteamP2PManager transport,
            ActorOperationSessionBinding session, HostCommandComposition host)
        {
            nextLeaseGeneration = nextLeaseGeneration == ulong.MaxValue ? 1UL : nextLeaseGeneration + 1UL;
            heldLeaseGeneration = nextLeaseGeneration;
            heldVendor = vendor.unique_id;
            heldVendorObject = vendor;
            heldGui = gui;
            heldClientSender = clientSender;
            heldTransport = transport;
            heldSession = session;
            heldHostComposition = host;
            heldRevision = revision;
            heldByHost = byHost;
            leaseExpiresAt = byHost
                ? HostClockSeconds() + WorkstationLeasePolicy.LeaseSeconds
                : memberExpiryAtSend;
        }

        private static bool TryCaptureMemberSession(HostCommandClientSender sender,
            out SteamP2PManager transport, out ActorOperationSessionBinding session)
        {
            transport = SteamP2PManager.Instance;
            session = transport?.WorldEntryAdmissionSession;
            return sender != null && ReferenceEquals(HostCommandClientSender.Current, sender) &&
                !sender.IsClosed && transport != null && session != null &&
                session.Role == ActorOperationSessionRole.Client && session.Epoch != 0UL &&
                session.Epoch == sender.SessionEpoch && session.HostSteamId == sender.HostSteamId &&
                session.LocalActorSteamId == sender.ActorSteamId &&
                sender.ActorSteamId == SteamIdCharacterResolver.LocalSteamId &&
                SteamUser.GetSteamID().m_SteamID == sender.ActorSteamId &&
                transport.TryGetSessionEpoch(out ulong epoch) && epoch == session.Epoch;
        }

        private static bool MemberSessionIsCurrent(HostCommandClientSender sender,
            SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            return sender != null && !sender.IsClosed && ReferenceEquals(HostCommandClientSender.Current, sender) &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) && session != null &&
                session.Role == ActorOperationSessionRole.Client && session.Epoch != 0UL &&
                sender.SessionEpoch == session.Epoch && sender.HostSteamId == session.HostSteamId &&
                sender.ActorSteamId == session.LocalActorSteamId &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                transport.TryGetSessionEpoch(out ulong epoch) && epoch == session.Epoch &&
                SteamUser.GetSteamID().m_SteamID == session.LocalActorSteamId;
        }

        private static string CaptureOfferFingerprint(VendorGUI gui)
        {
            Trading trading = gui?.trading;
            if (trading?.player_offer?.inventory == null ||
                trading.trader?.cur_offer?.inventory == null || trading.trader.vendor_data == null)
                return null;

            try
            {
                float totalBalance = trading.GetTotalBalance();
                if (!WorkstationLeasePolicy.IsFinite(totalBalance))
                    return null;

                var ancestors = new HashSet<Item>(new ItemReferenceComparer());
                int nodeCount = 0;
                if (!IsRepresentableOffer(trading.player_offer.inventory, ancestors, ref nodeCount) ||
                    !IsRepresentableOffer(trading.trader.cur_offer.inventory, ancestors, ref nodeCount))
                    return null;

                var fingerprint = new StringBuilder(128);
                AppendOfferItems(fingerprint, 'P', trading.player_offer.inventory);
                AppendOfferItems(fingerprint, 'V', trading.trader.cur_offer.inventory);
                AppendFloatBits(fingerprint, trading.player_money);
                AppendFloatBits(fingerprint, trading.trader.cur_money);
                AppendFloatBits(fingerprint, totalBalance);
                return fingerprint.ToString();
            }
            catch
            {
                // An incomplete or unserializable offer is never authorized for native commit.
                return null;
            }
        }

        private static void AppendOfferItems(StringBuilder fingerprint, char side,
            List<Item> items)
        {
            fingerprint.Append(side).Append(items.Count).Append(':');
            for (int i = 0; i < items.Count; i++)
            {
                AppendItem(fingerprint, items[i], 0);
            }
        }

        private static bool IsRepresentableOffer(List<Item> items,
            HashSet<Item> ancestors, ref int nodeCount)
        {
            if (items == null || items.Count > MaxNativeOfferItemNodes)
                return false;
            for (int i = 0; i < items.Count; i++)
                if (!IsRepresentableItem(items[i], 0, ancestors, ref nodeCount))
                    return false;
            return true;
        }

        private static bool IsRepresentableItem(Item item, int depth,
            HashSet<Item> ancestors, ref int nodeCount)
        {
            if (item == null || depth > MaxNativeItemDepth ||
                ++nodeCount > MaxNativeOfferItemNodes || !ancestors.Add(item))
                return false;

            List<Item> primary = item.inventory;
            List<Item> secondary = item.secondary_inventory;
            bool hasChildren = (primary != null && primary.Count != 0) ||
                (secondary != null && secondary.Count != 0);
            if ((primary?.Count ?? 0) > MaxNativeOfferItemNodes ||
                (secondary?.Count ?? 0) > MaxNativeOfferItemNodes ||
                depth == MaxNativeItemDepth && hasChildren)
            {
                ancestors.Remove(item);
                return false;
            }

            if (primary != null)
                for (int i = 0; i < primary.Count; i++)
                    if (!IsRepresentableItem(primary[i], depth + 1, ancestors, ref nodeCount))
                    {
                        ancestors.Remove(item);
                        return false;
                    }
            if (secondary != null)
                for (int i = 0; i < secondary.Count; i++)
                    if (!IsRepresentableItem(secondary[i], depth + 1, ancestors, ref nodeCount))
                    {
                        ancestors.Remove(item);
                        return false;
                    }

            ancestors.Remove(item);
            return true;
        }

        private static void AppendItem(StringBuilder fingerprint, Item item, int depth)
        {
            string serialized = item.ToJSON(depth);
            if (serialized == null)
                throw new InvalidOperationException("The offer item could not be serialized.");
            fingerprint.Append(depth).Append(':').Append(serialized.Length).Append(':').Append(serialized);
            AppendItemChildren(fingerprint, 'I', item.inventory, depth);
            AppendItemChildren(fingerprint, 'S', item.secondary_inventory, depth);
        }

        private static void AppendItemChildren(StringBuilder fingerprint, char kind,
            List<Item> items, int parentDepth)
        {
            fingerprint.Append(kind);
            if (items == null)
            {
                fingerprint.Append("N:");
                return;
            }
            fingerprint.Append(items.Count).Append(':');
            for (int i = 0; i < items.Count; i++)
                AppendItem(fingerprint, items[i], parentDepth + 1);
        }

        private sealed class ItemReferenceComparer : IEqualityComparer<Item>
        {
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);

            public int GetHashCode(Item item) =>
                ReferenceEquals(item, null) ? 0 : RuntimeHelpers.GetHashCode(item);
        }

        private static void AppendFloatBits(StringBuilder fingerprint, float value)
        {
            fingerprint.Append(BitConverter.ToInt32(BitConverter.GetBytes(value), 0)).Append(':');
        }

        private static void CloseStaleOpenGrant(long vendorId, uint revision,
            HostCommandClientSender sender, SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            // A stale duplicate grant for an already-open exact lifetime is not allowed to close that window.
            if (heldVendor == vendorId && !heldByHost && heldRevision == revision &&
                MemberSessionIsCurrent(heldClientSender, heldTransport, heldSession))
                return;
            if (pendingOpenRequestId != 0UL && pendingOpenVendor == vendorId)
            {
                if (ReferenceEquals(pendingOpenSender, sender) && ReferenceEquals(pendingOpenTransport, transport) &&
                    ReferenceEquals(pendingOpenSession, session) &&
                    MemberSessionIsCurrent(pendingOpenSender, pendingOpenTransport, pendingOpenSession))
                    return;
            }
            if (MemberSessionIsCurrent(sender, transport, session))
                VendorTradeLeaseSend.TrySend(VendorTradeLeaseWire.CloseKind, vendorId, revision, null, out string _);
        }

        private static ulong NextOpenRequestId()
        {
            nextOpenRequestId = nextOpenRequestId == ulong.MaxValue ? 1UL : nextOpenRequestId + 1UL;
            return nextOpenRequestId;
        }

        private static void ClearPendingOpen()
        {
            pendingOpenRequestId = 0UL;
            pendingOpenVendor = 0L;
            pendingOpenGui = null;
            pendingOpenSender = null;
            pendingOpenTransport = null;
            pendingOpenSession = null;
        }

        private static void ShowBusyNotice(WorldGameObject vendor)
        {
            BaseCharacterComponent character = MainGame.me?.player_char;
            WorldGameObject speaker = character?.wgo;
            if (speaker == null)
                return;
            SpeechBubbleGUI.ShowMessage(
                speaker_id: speaker.unique_id,
                txt: "Someone is already trading with this vendor.",
                link: speaker.transform,
                on_disappeared: null,
                show_to_left: false,
                use_world_cam: true,
                type: SpeechBubbleGUI.SpeechBubbleType.Talk,
                is_player: true);
        }

        private static float HostClockSeconds()
        {
            return SteamP2PManager.HostCommandNowTicks() / 10000000f;
        }
    }
}
