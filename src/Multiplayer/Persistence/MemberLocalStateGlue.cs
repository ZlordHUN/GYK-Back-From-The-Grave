using System;
using System.Collections.Generic;
using BepInEx;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Thin product glue for <see cref="MemberLocalStateStore"/> (decision CE, CB, CM). It binds the store to the
    /// campaign and the local player of the current member session and forwards each change. A host, a session
    /// without a typed campaign or an unusable store does nothing, and never blocks a join. Not compiled by the
    /// portable suites: the store's own suite covers its rules, and the call sites are source-pinned.
    /// </summary>
    internal static class MemberLocalStateGlue
    {
        /// <summary>Binds the store to this member's campaign and local player. False for a host or an unbound session.</summary>
        internal static bool TryBindCurrentSession(out MemberLocalStateStore store)
        {
            store = null;
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding session;
                if (transport == null || !transport.TryGetStateReceiverSession(out session) || session == null ||
                    session.Role != ActorOperationSessionRole.Client)
                    return false;
                CampaignOperationBinding campaign;
                CampaignOperationBindingStatus status =
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session, out campaign);
                if (status != CampaignOperationBindingStatus.Bound || campaign == null || campaign.AdmittedHead == null)
                {
                    if (MemberLocalStateStore.Local.TakeReport("no typed campaign"))
                        Log("the member store is not bound (" + status + "): no typed campaign, so nothing is stored");
                    return false;
                }
                MemberLocalStateStore local = MemberLocalStateStore.Local;
                MemberLocalStateFailure failure;
                if (!local.Bind(Paths.ConfigPath, campaign.AdmittedHead.CampaignId, session.LocalActorSteamId,
                        Log, out failure))
                    return false;
                store = local;
                return true;
            }
            catch (Exception ex)
            {
                Log("the member store is not bound: " + ex.Message);
                return false;
            }
        }

        // P2A-S30. The in-memory store is cleared when the exact member session changes.
        // Typed store lookups always recapture the current authenticated campaign head.
        private static ActorOperationSessionBinding memoryAwardSession;
        private static readonly object noTypedAwardBinding = new object();
        private static readonly object unavailableAwardBinding = new object();

        /// <summary>
        /// P2A-S30. Resolves the store for this member's current actor session and host epoch. Every call recaptures the
        /// authenticated campaign head, checks the actor/session and checks the same binding again after opening the
        /// store, before exposing the mutable singleton. A raw legacy save with no typed campaign uses session memory;
        /// a refused or unreadable typed head gets no store and cannot fall back to that memory. A read-only file of an
        /// unknown format can be returned, but its writes fail and the item stays on the ground.
        /// </summary>
        internal static bool TryGetAwardStore(out MemberLocalStateStore store, out ulong sessionEpoch)
        {
            store = null;
            sessionEpoch = 0UL;
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding session;
                if (transport == null || !transport.TryGetStateReceiverSession(out session) || session == null ||
                    session.Role != ActorOperationSessionRole.Client || session.Epoch == 0UL ||
                    session.LocalActorSteamId == 0UL || !IsCurrentAwardSession(transport, session)) return false;
                MemberLocalStateStore typed = MemberLocalStateStore.Local;
                CampaignOperationBinding campaign;
                CampaignOperationBindingStatus status =
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session, out campaign);
                MemberLocalStateFailure failure;
                MemberAwardStoreBindingKind bindingKind;
                Guid campaignId = Guid.Empty;
                bool currentCampaignBinding = false;
                bool currentMemorySession = false;
                if (status == CampaignOperationBindingStatus.Bound && campaign != null && campaign.AdmittedHead != null)
                {
                    campaignId = campaign.AdmittedHead.CampaignId;
                    if (!IsCurrentAwardCampaignBinding(transport, session, campaign))
                        return false;
                    if (!typed.Bind(Paths.ConfigPath, campaign.AdmittedHead.CampaignId, session.LocalActorSteamId,
                            Log, out failure)) return false;
                    currentCampaignBinding = IsCurrentAwardCampaignBinding(transport, session, campaign);
                    bindingKind = MemberAwardStoreBindingKind.TypedCampaign;
                }
                else if (status == CampaignOperationBindingStatus.NoTypedCampaign)
                {
                    MemberLocalStateStore memory = MemberLocalStateStore.SessionOnly;
                    if (!ReferenceEquals(session, memoryAwardSession))
                    {
                        memory.Clear();
                        memoryAwardSession = session;
                    }
                    if (!memory.BindSessionOnly(session.LocalActorSteamId, Log, out failure)) return false;
                    currentMemorySession = ReferenceEquals(session, memoryAwardSession) &&
                        IsCurrentAwardSession(transport, session);
                    if (memory.TakeReport("award session only"))
                        Log("the award store is in memory: no typed campaign, so its receipts last for this session only");
                    bindingKind = MemberAwardStoreBindingKind.NoTypedCampaign;
                }
                else
                {
                    if (MemberLocalStateStore.SessionOnly.TakeReport("award head " + status))
                        Log("the award store is not bound: the typed campaign's head could not be read (" + status + ")");
                    return false;
                }

                // Head reads and file binds can reenter session/campaign setup.
                // Recheck the exact actor/session and campaign binding immediately
                // before returning either mutable singleton.
                if (bindingKind == MemberAwardStoreBindingKind.TypedCampaign)
                    currentCampaignBinding = currentCampaignBinding &&
                        IsCurrentAwardCampaignBinding(transport, session, campaign);
                return MemberAwardStoreSelector.TrySelect(typed, MemberLocalStateStore.SessionOnly,
                    bindingKind, IsCurrentAwardSession(transport, session), currentCampaignBinding,
                    currentMemorySession, campaignId, session.LocalActorSteamId, session.Epoch,
                    out store, out sessionEpoch);
            }
            catch (Exception ex)
            {
                Log("the award store is not bound: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Returns a cheap identity for the current award binding. This checks the authenticated actor and exact session,
        /// then reads only the coordinator's passive enrollment identity. It does not read a campaign head or touch either
        /// store. The token only tells CombatSync when to repeat its fully validated bind recovery.
        /// </summary>
        internal static object GetAwardBindingIdentity(ActorOperationSessionBinding session)
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null || !IsCurrentAwardSession(transport, session))
                    return unavailableAwardBinding;
                if (!ActiveCampaignEnrollmentCoordinator.TryGetSessionEnrollmentIdentity(
                        transport, session, out object identity))
                    return unavailableAwardBinding;
                return identity ?? noTypedAwardBinding;
            }
            catch (Exception)
            {
                return unavailableAwardBinding;
            }
        }

        private static bool IsCurrentAwardSession(SteamP2PManager transport,
            ActorOperationSessionBinding session)
        {
            if (transport == null || session == null || session.Role != ActorOperationSessionRole.Client ||
                session.Epoch == 0UL || session.LocalActorSteamId == 0UL ||
                SteamUser.GetSteamID().m_SteamID != session.LocalActorSteamId ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, session))
                return false;
            return transport.IsStateReceiverSessionBound(session);
        }

        private static bool IsCurrentAwardCampaignBinding(SteamP2PManager transport,
            ActorOperationSessionBinding session, CampaignOperationBinding campaign)
        {
            if (campaign == null || campaign.AdmittedHead == null ||
                campaign.AdmittedHead.CampaignId == Guid.Empty ||
                !IsCurrentAwardSession(transport, session) || !campaign.IsPassiveCurrent())
                return false;
            if (!ReferenceEquals(campaign.ReadCurrentHead(), campaign.AdmittedHead))
                return false;
            return campaign.IsPassiveCurrent() && IsCurrentAwardSession(transport, session);
        }

        /// <summary>
        /// P2D-S6. Binds the kill outcome store to this member's typed campaign and local player. Only a session with no
        /// typed campaign keeps the kill's session memory alone (NoTypedCampaign). Everything else that is not a bound,
        /// authenticated campaign head (a head that cannot be read now, a session or role that cannot be told, an unusable
        /// store root, a failure) is Refused: the kill must be refused then, not applied with no stored row.
        /// </summary>
        internal static MemberKillStoreBinding TryBindKillOutcomeStore(out MemberKillOutcomeStore store)
        {
            store = null;
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding session;
                if (transport == null || !transport.TryGetStateReceiverSession(out session) || session == null ||
                    session.Role != ActorOperationSessionRole.Client)
                {
                    Log("the kill store is not bound: no member session can be told");
                    return MemberKillStoreBinding.Refused;
                }
                CampaignOperationBinding campaign;
                CampaignOperationBindingStatus status =
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session, out campaign);
                if (status == CampaignOperationBindingStatus.NoTypedCampaign)
                    return MemberKillStoreBinding.NoTypedCampaign;
                if (status != CampaignOperationBindingStatus.Bound || campaign == null || campaign.AdmittedHead == null)
                {
                    Log("the kill store is not bound: the typed campaign's head could not be read (" + status + ")");
                    return MemberKillStoreBinding.Refused;
                }
                MemberKillOutcomeStore local = MemberKillOutcomeStore.Local;
                MemberLocalStateFailure failure;
                if (!local.Bind(Paths.ConfigPath, campaign.AdmittedHead.CampaignId, session.LocalActorSteamId,
                        Log, out failure))
                {
                    Log("the kill store is not bound: " + failure);
                    return MemberKillStoreBinding.Refused;
                }
                store = local;
                return MemberKillStoreBinding.Bound;
            }
            catch (Exception ex)
            {
                Log("the kill store is not bound: " + ex.Message);
                return MemberKillStoreBinding.Refused;
            }
        }

        /// <summary>
        /// Restores the stored applied-day watermark into a fresh clock session and forwards each later move to the
        /// store. A host never binds, so its clock keeps no store. Called once per new clock session.
        /// </summary>
        internal static void AttachClockWatermark(AuthoritativeClockCatchUp clock)
        {
            clock.DailyWatermarkMoved = null;
            MemberLocalStateStore store;
            if (!TryBindCurrentSession(out store)) return;
            if (!clock.TryRestoreDailyWatermark(store.Watermark, store.CopyPartialDays()))
            {
                Log("the stored watermark was refused; catch-up starts from the loaded day");
                return;
            }
            clock.DailyWatermarkMoved = (watermark, partialDays) =>
            {
                MemberLocalStateFailure failure;
                store.TrySetWatermark(watermark, partialDays, out failure);
            };
        }

        /// <summary>Stores one queued fish outcome, before its first send.</summary>
        internal static void RecordFishOutcome(ulong hostSteamId, string fishId, string craftId)
        {
            MemberLocalStateStore store;
            MemberLocalStateFailure failure;
            if (!TryBindCurrentSession(out store)) return;
            if (!store.TryRecordFish(hostSteamId, fishId, craftId, out failure))
                Log("a fish outcome was not stored: " + failure);
        }

        /// <summary>Forgets a fish outcome once a host snapshot confirmed its craft.</summary>
        internal static void ForgetFishOutcome(string craftId)
        {
            MemberLocalStateStore store = MemberLocalStateStore.Local;
            MemberLocalStateFailure failure;
            if (store.IsBound) store.TryRemoveFish(craftId, out failure);
        }

        /// <summary>The stored fish outcomes for this host. Outcomes kept for another host are dropped.</summary>
        internal static bool TryCopyStoredFish(ulong hostSteamId, out List<MemberFishOutcomeEntry> fish)
        {
            fish = new List<MemberFishOutcomeEntry>();
            MemberLocalStateStore store;
            if (!TryBindCurrentSession(out store)) return false;
            if (store.FishCount == 0) return true;
            if (store.FishHostSteamId != hostSteamId)
            {
                MemberLocalStateFailure failure;
                store.TryClearFish(out failure);
                return true;
            }
            fish = store.CopyFish();
            return true;
        }

        /// <summary>Stores a death receipt before the penalty's first send. A receipt already held is kept once.</summary>
        internal static void RecordDeathReceipt(PlayerDeathReceipt receipt)
        {
            MemberLocalStateStore store;
            MemberLocalStateFailure failure;
            if (!TryBindCurrentSession(out store))
            {
                Log("a death receipt was not stored: no bound member session");
                return;
            }
            var entry = new MemberDeathReceiptEntry(receipt.VictimSteamId, receipt.DeathNumber, receipt.Nonce,
                receipt.PenaltyRed, receipt.PenaltyGreen, receipt.PenaltyBlue, receipt.RestoredHp);
            if (!store.TryAddReceipt(entry, out failure) && failure != MemberLocalStateFailure.DuplicateReceipt)
                Log("a death receipt was not stored: " + failure);
        }

        /// <summary>Forgets a death receipt once the host answered it.</summary>
        internal static void ForgetDeathReceipt(PlayerDeathReceipt receipt)
        {
            MemberLocalStateStore store = MemberLocalStateStore.Local;
            MemberLocalStateFailure failure;
            if (store.IsBound)
                store.TryRemoveReceipt(receipt.VictimSteamId, receipt.DeathNumber, receipt.Nonce, out failure);
        }

        /// <summary>The stored death receipts of this campaign and player, to be sent again until answered.</summary>
        internal static bool TryCopyStoredReceipts(out List<MemberDeathReceiptEntry> receipts)
        {
            receipts = new List<MemberDeathReceiptEntry>();
            MemberLocalStateStore store;
            if (!TryBindCurrentSession(out store)) return false;
            receipts = store.CopyReceipts();
            return true;
        }

        private static void Log(string message)
        {
            CoopMod.Logger.LogInfo("[MemberState] " + message);
        }
    }
}
