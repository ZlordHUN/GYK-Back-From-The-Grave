using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Globalization;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        internal const byte SubDropClaimRequest = 11;
        internal const byte SubDropClaimResult = 12;
        internal const byte SubDropClaimCancel = 13;
        // Phase A WP-14: the member's report that it does not collect a granted claim (same layout as a cancel).
        internal const byte SubDropClaimDecline = 16;
        // Phase D d-drop3: the member's outcome request for one claim (member to host) and the host's answer (host to
        // member). Each body starts with DropOutcomePolicy.WireVersion, its own frame version step.
        internal const byte SubDropOutcomeQuery = 19;
        internal const byte SubDropOutcomeAnswer = 20;
        /// <summary>d-wgo7b: the winner's partial collect, broadcast; the host consumes its grant and reduces its drop once.</summary>
        internal const byte SubDropPartialCollect = 28;
        private const float DropClaimDenialRememberSeconds = 1f;
        private const float ConfirmedBagDropSettlementLifetimeSeconds = 120f;
        private const int MaxConfirmedBagDropSettlements = 128;
        private sealed class DropClaimRuntimeState
        {
            internal readonly DropClaimTable HostClaims = new DropClaimTable();
            internal readonly DropClaimRound HostRound = new DropClaimRound();
            internal readonly Dictionary<string, PendingDropClaim> PendingClaims =
                new Dictionary<string, PendingDropClaim>(StringComparer.Ordinal);
            // A host partial count that reached personal inventory is never applied twice. Its exact receipt is retried
            // until durable, then the same pinned drop is reduced and announced once.
            internal readonly Dictionary<string, PendingDropClaim> PendingPartialSettlements =
                new Dictionary<string, PendingDropClaim>(StringComparer.Ordinal);
            // A member's measured positive underfill is remembered while its requested receipt is corrected. The claim
            // retains the exact actor, session, inventory and drop references; retries only finish that settlement.
            internal readonly Dictionary<string, PendingDropClaim> PendingMemberPartialSettlements =
                new Dictionary<string, PendingDropClaim>(StringComparer.Ordinal);
        internal readonly Dictionary<string, float> RecentDenials =
                new Dictionary<string, float>(StringComparer.Ordinal);
            // Current membership token for requesters whose claims are live.
            // Explicit peer release removes the token; round entries retain the
            // old reference and cannot be admitted or published after rejoin.
            internal readonly Dictionary<ulong, object> RequesterLifetimes =
                new Dictionary<ulong, object>();
            // Phase A SAVECUT: pickup requests held while the item hold is on, replayed once it is off.
            internal readonly SaveCutHeldQueue<HeldPickupRequest> HeldPickups =
                new SaveCutHeldQueue<HeldPickupRequest>();
            // Phase D decision 76: the member's one outstanding overhead carry claim.
            internal readonly CarryPickupHold CarryHold = new CarryPickupHold();
            internal readonly Dictionary<string, ConfirmedBagDropSettlement>
                ConfirmedBagDropSettlements =
                    new Dictionary<string, ConfirmedBagDropSettlement>(StringComparer.Ordinal);
        }

        internal sealed class ConfirmedBagDropSettlementCapture
        {
            internal ulong ActorSteamId;
            internal CharacterHandleContinuation Actor;
            internal ActorOperationSessionBinding Session;
            internal object RequesterLifetime;
            internal DropIdentityLifetimeState<DropResGameObject> Lifetime;
            internal string ReportDropId;
            internal string CanonicalDropId;
            internal string[] AliasDropIds;
            internal Item NativeCopy;
            internal string ItemId;
            internal int Value;
            internal float CapturedAt;
            internal DropIdentityLifetimeScope OperationScope;
            internal object Lease;
        }

        internal sealed class ConfirmedBagDropSettlement
        {
            internal string Key;
            internal object RuntimeState;
            internal ulong ActorSteamId;
            internal CharacterHandleContinuation Actor;
            internal ActorOperationSessionBinding Session;
            internal object RequesterLifetime;
            internal DropIdentityLifetimeState<DropResGameObject> Lifetime;
            internal DropIdentityLifetimeScope OperationScope;
            internal object Lease;
            internal string ReportDropId;
            internal string CanonicalDropId;
            internal string[] AliasDropIds;
            internal Item NativeCopy;
            internal string ItemId;
            internal int Value;
            internal float ConfirmedAt;
        }

        private DropClaimRuntimeState dropClaimRuntimeState;
        private DropClaimTable hostDropClaims => dropClaimRuntimeState?.HostClaims;
        private DropClaimRound hostDropClaimRound => dropClaimRuntimeState?.HostRound;
        private Dictionary<string, PendingDropClaim> pendingDropClaims => dropClaimRuntimeState?.PendingClaims;
        private Dictionary<string, float> recentDropClaimDenials => dropClaimRuntimeState?.RecentDenials;
        private SaveCutHeldQueue<HeldPickupRequest> heldPickups => dropClaimRuntimeState?.HeldPickups;
        private CarryPickupHold carryHold => dropClaimRuntimeState?.CarryHold;
        internal CarryHoldState TestCarryHoldState => carryHold?.State ?? CarryHoldState.Idle;
        // Never reset on sync restart: old replies must not name a fresh attempt.
        private static ulong nextDropClaimAttempt;
        // Phase D d-drop3: production keeps outcome requests on. A suite that counts claim frames over a long unanswered
        // window may turn them off; its outcome requests are then tested on their own.
        internal bool OutcomeQueriesEnabled = true;
        // Phase D d-drop3: the session the held awards were last asked about, so each bind asks once.
        private ActorOperationSessionBinding outcomeBindSession;
        // P2A-S30: which held awards are asked about again while the session runs (see SettleHeldAwards).
        private readonly HeldAwardSettler heldAwardSettler = new HeldAwardSettler();
        // Cheap, per-sync hint only. A successful empty read stays idle; local receipt writes arm polling. Binding identity
        // changes restart the validated cleanup/read, including raw-to-typed changes inside the same actor session.
        private bool hasUnreconciledHeldAwards;
        private float nextHeldAwardCheckAt;
        private object outcomeBindAwardIdentity;
        private bool memberAwardBindRecoveryPending;
        private bool memberAwardForeignSessionsForgotten;
        private bool memberAwardBindOfferSent;
        private float nextMemberAwardBindRecoveryAt;
        private static readonly object unknownMemberAwardBindingIdentity = new object();
        private static DropResGameObject acceptedAwardDrop;
        private static WorldGameObject acceptedAwardPlayer;
        private static Func<ActorOperationSessionBinding, string, WorldGameObject, Item,
            Item, bool, ushort, bool> localBagAcquisitionRecorder;
        // Phase A SAVECUT: the ask-preparer lane, its registration, and the token a held request carries (renewed on
        // every enable and disable, so an entry from an earlier cycle is stale).
        internal const string PickupAskLane = "combat.pickup";
        private SaveCutAskRegistration pickupAskRegistration;
        private object pickupHoldCycle = new object();
        private int heldPickupRefusals;

        internal static bool ConsumeAcceptedDropAward(DropResGameObject drop, WorldGameObject player)
        {
            if (!ReferenceEquals(drop, acceptedAwardDrop) || !ReferenceEquals(player, acceptedAwardPlayer))
                return false;
            acceptedAwardDrop = null;
            acceptedAwardPlayer = null;
            return true;
        }

        internal static void BindLocalBagAcquisitionRecorder(
            Func<ActorOperationSessionBinding, string, WorldGameObject, Item,
                Item, bool, ushort, bool> recorder) =>
            localBagAcquisitionRecorder = recorder;

        internal static void UnbindLocalBagAcquisitionRecorder(object owner)
        {
            Func<ActorOperationSessionBinding, string, WorldGameObject, Item,
                Item, bool, ushort, bool> recorder = localBagAcquisitionRecorder;
            if (ReferenceEquals(recorder?.Target, owner))
                localBagAcquisitionRecorder = null;
        }

        internal static bool TryGetConfirmedBagDropSettlement(
            ulong actorSteamId,
            CharacterHandleContinuation actor,
            ActorOperationSessionBinding session,
            string dropId,
            string itemId,
            int value,
            out object proof)
        {
            proof = null;
            CombatSync combat = Instance;
            return combat != null && combat.TryGetConfirmedBagDropSettlementCore(
                actorSteamId, actor, session, dropId, itemId, value,
                out proof);
        }

        internal static bool IsConfirmedBagDropSettlementCurrent(object proof)
        {
            CombatSync combat = Instance;
            return combat != null && combat.IsConfirmedBagDropSettlementCurrentCore(proof);
        }

        internal static bool IsConfirmedBagDropSettlementPassivelyCurrent(object proof)
        {
            CombatSync combat = Instance;
            return combat != null &&
                combat.IsConfirmedBagDropSettlementPassivelyCurrentCore(proof);
        }

        internal static bool TryCreateConfirmedBagDropNativeCopy(
            object proof, string itemId, out Item nativeCopy)
        {
            nativeCopy = null;
            CombatSync combat = Instance;
            return combat != null && combat.TryCreateConfirmedBagDropNativeCopyCore(
                proof, itemId, out nativeCopy);
        }

        private static string ConfirmedBagDropSettlementKey(
            ulong actorSteamId, string dropId) =>
            actorSteamId.ToString(CultureInfo.InvariantCulture) + "|" + (dropId ?? string.Empty);

        private bool TryGetConfirmedBagDropSettlementCore(
            ulong actorSteamId,
            CharacterHandleContinuation actor,
            ActorOperationSessionBinding session,
            string dropId,
            string itemId,
            int value,
            out object proof)
        {
            proof = null;
            if (!IsHost || !IsOnline || actorSteamId == 0UL || actor == null ||
                actor.SteamId != actorSteamId || session == null ||
                string.IsNullOrEmpty(itemId) || value != 1 ||
                !DropClaimPolicy.IsSaneClaimId(dropId) ||
                !EnsureDropIdentityLifetimeCurrent())
                return false;
            DropClaimRuntimeState state = dropClaimRuntimeState;
            string key = ConfirmedBagDropSettlementKey(actorSteamId, dropId);
            if (state == null || !state.ConfirmedBagDropSettlements.TryGetValue(
                    key, out ConfirmedBagDropSettlement settlement) ||
                settlement == null || settlement.ActorSteamId != actorSteamId ||
                !ReferenceEquals(settlement.Session, session) ||
                !SameBagDropActor(settlement.Actor, actor) ||
                !string.Equals(settlement.ReportDropId, dropId, StringComparison.Ordinal) ||
                !string.Equals(settlement.ItemId, itemId, StringComparison.Ordinal) ||
                settlement.Value != value ||
                !IsConfirmedBagDropSettlementCurrentCore(settlement))
                return false;
            proof = settlement;
            return true;
        }

        private bool IsConfirmedBagDropSettlementCurrentCore(object proof)
        {
            if (!(proof is ConfirmedBagDropSettlement settlement))
                return false;
            DropClaimRuntimeState state = dropClaimRuntimeState;
            DropIdentityLifetimeState<DropResGameObject> lifetime =
                dropIdentityLifetime;
            object lease = dropIdentityLease;
            if (!IsConfirmedBagDropSettlementPassiveCore(
                    settlement, state, lifetime, lease) ||
                !DropPlacementPolicy.IsEmptyNativeBag(settlement.NativeCopy))
                return false;

            SteamP2PManager transport =
                settlement.OperationScope?.SessionTransport as SteamP2PManager;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                !ReferenceEquals(currentSession, settlement.Session) ||
                !SteamIdCharacterResolver.TryResume(
                    settlement.Actor, out SteamIdCharacterHandle actor,
                    out CharacterHandleFailure _) ||
                actor == null || actor.SteamId != settlement.ActorSteamId)
                return false;
            // The final check is deliberately callback-free. The native session
            // query above may reenter and replace the runtime book, world, drop
            // lifetime, requester receipt, or an alias tombstone.
            return IsConfirmedBagDropSettlementPassiveCore(
                settlement, state, lifetime, lease);
        }

        private bool IsConfirmedBagDropSettlementPassivelyCurrentCore(object proof)
        {
            if (!(proof is ConfirmedBagDropSettlement settlement))
                return false;
            return IsConfirmedBagDropSettlementPassiveCore(
                settlement, dropClaimRuntimeState, dropIdentityLifetime,
                dropIdentityLease);
        }

        private bool IsConfirmedBagDropSettlementPassiveCore(
            ConfirmedBagDropSettlement settlement,
            DropClaimRuntimeState expectedState,
            DropIdentityLifetimeState<DropResGameObject> expectedLifetime,
            object expectedLease)
        {
            bool actorCurrent = settlement?.Actor != null &&
                SteamIdCharacterResolver.TryResume(
                    settlement.Actor, out SteamIdCharacterHandle currentActor,
                    out CharacterHandleFailure _) && currentActor != null &&
                currentActor.SteamId == settlement.ActorSteamId;
            if (settlement == null || expectedState == null ||
                !IsHost || !IsOnline || !IsSyncEnabled ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !ReferenceEquals(dropClaimRuntimeState, expectedState) ||
                !ReferenceEquals(settlement.RuntimeState, expectedState) ||
                !ReferenceEquals(expectedState.ConfirmedBagDropSettlements.TryGetValue(
                    settlement.Key, out ConfirmedBagDropSettlement current)
                        ? current : null, settlement) ||
                settlement.ActorSteamId == 0UL || settlement.Actor == null ||
                settlement.Actor.SteamId != settlement.ActorSteamId ||
                settlement.Session == null ||
                !ReferenceEquals(settlement.Lifetime, expectedLifetime) ||
                !ReferenceEquals(dropIdentityLifetime, expectedLifetime) ||
                !ReferenceEquals(dropIdentityLease, expectedLease) ||
                expectedLifetime == null || expectedLease == null ||
                !expectedLifetime.IsCurrentLease(this, expectedLease) ||
                !expectedLifetime.IsCurrentScope(settlement.OperationScope) ||
                !IsDropIdentityOperationPinsCurrent(settlement.OperationScope) ||
                !ReferenceEquals(settlement.OperationScope?.Session,
                    settlement.Session) ||
                !ReferenceEquals(settlement.OperationScope?.SessionTransport,
                    SteamP2PManager.Instance) ||
                !ReferenceEquals(
                    (settlement.OperationScope?.SessionTransport as SteamP2PManager)
                        ?.WorldEntryAdmissionSession,
                    settlement.Session) ||
                !IsDropClaimRequesterLifetimeCurrent(
                    settlement.ActorSteamId, settlement.RequesterLifetime) ||
                string.IsNullOrEmpty(settlement.Key) ||
                string.IsNullOrEmpty(settlement.ReportDropId) ||
                !DropClaimPolicy.IsSaneClaimId(settlement.ReportDropId) ||
                string.IsNullOrEmpty(settlement.CanonicalDropId) ||
                !DropClaimPolicy.IsSaneClaimId(settlement.CanonicalDropId) ||
                settlement.AliasDropIds == null || settlement.AliasDropIds.Length == 0 ||
                settlement.AliasDropIds.Length > DropClaimPolicy.MaxIdsPerRequest ||
                string.IsNullOrEmpty(settlement.ItemId) ||
                settlement.Value != 1 || settlement.NativeCopy == null ||
                !string.Equals(settlement.NativeCopy.id, settlement.ItemId, StringComparison.Ordinal) ||
                settlement.NativeCopy.value != settlement.Value ||
                Time.realtimeSinceStartup - settlement.ConfirmedAt >
                    ConfirmedBagDropSettlementLifetimeSeconds ||
                !expectedState.HostClaims.HasTombstone(
                    new[] { settlement.CanonicalDropId }) ||
                !actorCurrent)
                return false;

            for (int i = 0; i < settlement.AliasDropIds.Length; i++)
            {
                string alias = settlement.AliasDropIds[i];
                if (!DropClaimPolicy.IsSaneClaimId(alias) ||
                    !removedDropNetIds.Contains(alias) || dropsByNetId.ContainsKey(alias))
                    return false;
            }
            return true;
        }

        private bool TryCreateConfirmedBagDropNativeCopyCore(
            object proof, string itemId, out Item nativeCopy)
        {
            nativeCopy = null;
            if (!(proof is ConfirmedBagDropSettlement settlement) ||
                !string.Equals(settlement.ItemId, itemId, StringComparison.Ordinal) ||
                !IsConfirmedBagDropSettlementCurrentCore(proof))
                return false;
            try
            {
                Item copy = new Item(settlement.NativeCopy);
                if (!DropPlacementPolicy.IsEmptyNativeBag(copy,
                        () => IsConfirmedBagDropSettlementCurrentCore(proof)) ||
                    !string.Equals(copy.id, settlement.ItemId, StringComparison.Ordinal))
                    return false;
                if (!IsConfirmedBagDropSettlementCurrentCore(proof))
                    return false;
                nativeCopy = copy;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SameBagDropActor(
            CharacterHandleContinuation left,
            CharacterHandleContinuation right)
        {
            if (left == null || right == null || left.SteamId != right.SteamId ||
                left.RegistryId != right.RegistryId ||
                left.SessionGeneration != right.SessionGeneration ||
                left.AdmissionGeneration != right.AdmissionGeneration ||
                !SteamIdCharacterResolver.TryResume(
                    left, out SteamIdCharacterHandle leftHandle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryResume(
                    right, out SteamIdCharacterHandle rightHandle,
                    out CharacterHandleFailure _))
                return false;
            return ReferenceEquals(leftHandle, rightHandle);
        }

        private static bool IsBagDropActorCurrent(
            CSteamID sender, CharacterHandleContinuation actor)
        {
            return sender != CSteamID.Nil && actor != null &&
                actor.SteamId == sender.m_SteamID &&
                SteamIdCharacterResolver.TryResolve(
                    sender, out SteamIdCharacterHandle resolved,
                    out CharacterHandleFailure _) && resolved != null &&
                resolved.SteamId == sender.m_SteamID &&
                SteamIdCharacterResolver.TryResume(
                    actor, out SteamIdCharacterHandle resumed,
                    out CharacterHandleFailure _) &&
                ReferenceEquals(resolved, resumed);
        }

        private bool TryCaptureConfirmedBagDropSettlement(
            CSteamID sender,
            object requesterLifetime,
            string reportDropId,
            DropResGameObject drop,
            Item item,
            string itemId,
            int value,
            DropIdentityLifetimeScope operationScope,
            DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease,
            out ConfirmedBagDropSettlementCapture capture)
        {
            capture = null;
            if (sender == CSteamID.Nil || requesterLifetime == null ||
                string.IsNullOrEmpty(itemId) || value != 1 || item == null || drop == null ||
                !DropPlacementPolicy.IsEmptyNativeBag(item) ||
                !DropClaimPolicy.IsSaneClaimId(reportDropId) ||
                !IsCurrentDropCollectPeerStillAuthorized(
                    sender, requesterLifetime, operationScope, lifetime, lease) ||
                !IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope) ||
                !IsUsableDrop(drop) || !ReferenceEquals(drop.res, item) ||
                !string.Equals(item.id, itemId, StringComparison.Ordinal) || item.value != value)
                return false;
            if (!dropsByNetId.TryGetValue(
                    reportDropId, out DropResGameObject tracked) ||
                !ReferenceEquals(tracked, drop))
                return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                !ReferenceEquals(session, operationScope?.Session) ||
                !SteamIdCharacterResolver.TryResolve(
                    sender, out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) || handle == null ||
                handle.SteamId != sender.m_SteamID ||
                !SteamIdCharacterResolver.TryCapture(
                    handle, out CharacterHandleContinuation actor,
                    out CharacterHandleFailure _) || actor == null ||
                actor.SteamId != sender.m_SteamID)
                return false;

            List<string> ids = CollectKnownClaimIds(drop);
            if (!IsCurrentDropCollectPeerStillAuthorized(
                    sender, requesterLifetime, operationScope, lifetime, lease) ||
                !IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope) ||
                !IsBagDropActorCurrent(sender, actor) ||
                !ReferenceEquals(drop.res, item) ||
                !string.Equals(item.id, itemId, StringComparison.Ordinal) ||
                item.value != value || ids == null || ids.Count == 0 ||
                ids.Count > DropClaimPolicy.MaxIdsPerRequest)
                return false;

            var aliases = new List<string>(ids.Count);
            bool containsReportId = false;
            foreach (string id in ids)
            {
                if (!DropClaimPolicy.IsSaneClaimId(id) || aliases.Contains(id) ||
                    !dropsByNetId.TryGetValue(id, out DropResGameObject aliasDrop) ||
                    !ReferenceEquals(aliasDrop, drop) ||
                    !lifetime.TryGetBinding(id, out DropResGameObject boundDrop, out _) ||
                    !ReferenceEquals(boundDrop, drop))
                    return false;
                aliases.Add(id);
                if (string.Equals(id, reportDropId, StringComparison.Ordinal))
                    containsReportId = true;
            }
            string canonicalDropId = CanonicalDropId(aliases);
            if (!containsReportId || !DropClaimPolicy.IsSaneClaimId(canonicalDropId))
                return false;

            Item detachedCopy;
            try { detachedCopy = new Item(item); }
            catch (Exception) { return false; }
            if (!DropPlacementPolicy.IsEmptyNativeBag(detachedCopy) ||
                !string.Equals(detachedCopy.id, itemId, StringComparison.Ordinal) ||
                detachedCopy.value != value ||
                !IsCurrentDropCollectPeerStillAuthorized(
                    sender, requesterLifetime, operationScope, lifetime, lease) ||
                !IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope) ||
                !IsBagDropActorCurrent(sender, actor) ||
                !ReferenceEquals(drop.res, item) ||
                !string.Equals(item.id, itemId, StringComparison.Ordinal) || item.value != value)
                return false;

            capture = new ConfirmedBagDropSettlementCapture
            {
                ActorSteamId = sender.m_SteamID,
                Actor = actor,
                Session = session,
                RequesterLifetime = requesterLifetime,
                Lifetime = lifetime,
                ReportDropId = reportDropId,
                CanonicalDropId = canonicalDropId,
                AliasDropIds = aliases.ToArray(),
                NativeCopy = detachedCopy,
                ItemId = itemId,
                Value = value,
                CapturedAt = Time.realtimeSinceStartup,
                OperationScope = operationScope,
                Lease = lease
            };
            return true;
        }

        private bool TryCommitConfirmedBagDropSettlement(
            ConfirmedBagDropSettlementCapture capture,
            IList<string> removedAliasDropIds)
        {
            // Pin the exact state book and identity lease before any native
            // content/session checks. Those reads can reenter and replace both.
            DropClaimRuntimeState state = dropClaimRuntimeState;
            DropClaimTable claims = state?.HostClaims;
            DropIdentityLifetimeState<DropResGameObject> lifetime =
                dropIdentityLifetime;
            object lease = dropIdentityLease;
            if (capture == null || capture.ActorSteamId == 0UL ||
                capture.Actor == null || capture.Session == null ||
                capture.RequesterLifetime == null || capture.Lifetime == null ||
                capture.AliasDropIds == null || capture.AliasDropIds.Length == 0 ||
                capture.AliasDropIds.Length > DropClaimPolicy.MaxIdsPerRequest ||
                removedAliasDropIds == null ||
                removedAliasDropIds.Count != capture.AliasDropIds.Length ||
                !ReferenceEquals(lifetime, capture.Lifetime) ||
                !ReferenceEquals(lease, capture.Lease) ||
                !IsCapturedDropIdentityOperationCurrent(
                    lifetime, lease, capture.OperationScope) ||
                !IsCurrentDropCollectPeerStillAuthorized(
                    new CSteamID(capture.ActorSteamId), capture.RequesterLifetime,
                    capture.OperationScope, lifetime, lease) ||
                !DropClaimPolicy.IsSaneClaimId(capture.ReportDropId) ||
                !DropClaimPolicy.IsSaneClaimId(capture.CanonicalDropId) ||
                !string.Equals(capture.ItemId, capture.NativeCopy?.id, StringComparison.Ordinal) ||
                capture.Value != 1 || capture.NativeCopy?.value != capture.Value ||
                !DropPlacementPolicy.IsEmptyNativeBag(capture.NativeCopy) ||
                claims == null ||
                !claims.HasTombstone(new[] { capture.CanonicalDropId }))
                return false;

            var removedAliases = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < removedAliasDropIds.Count; i++)
                if (!DropClaimPolicy.IsSaneClaimId(removedAliasDropIds[i]) ||
                    !removedAliases.Add(removedAliasDropIds[i]))
                    return false;
            for (int i = 0; i < capture.AliasDropIds.Length; i++)
                if (!removedAliases.Contains(capture.AliasDropIds[i]))
                    return false;

            for (int i = 0; i < capture.AliasDropIds.Length; i++)
            {
                string alias = capture.AliasDropIds[i];
                if (!DropClaimPolicy.IsSaneClaimId(alias) ||
                    !removedDropNetIds.Contains(alias) || dropsByNetId.ContainsKey(alias))
                    return false;
            }

            SteamP2PManager transport =
                capture.OperationScope?.SessionTransport as SteamP2PManager;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                !ReferenceEquals(currentSession, capture.Session) ||
                !ReferenceEquals(currentSession, capture.OperationScope?.Session) ||
                !SteamIdCharacterResolver.TryResume(
                    capture.Actor, out SteamIdCharacterHandle actor,
                    out CharacterHandleFailure _) || actor == null ||
                actor.SteamId != capture.ActorSteamId)
                return false;

            string key = ConfirmedBagDropSettlementKey(
                capture.ActorSteamId, capture.ReportDropId);
            if (!IsConfirmedBagDropSettlementCapturePassivelyCurrent(
                    capture, state, claims, lifetime, lease, key,
                    removedAliases))
                return false;
            if (state.ConfirmedBagDropSettlements.TryGetValue(
                    key, out ConfirmedBagDropSettlement existing))
                return existing != null &&
                    ReferenceEquals(existing.Session, capture.Session) &&
                    SameBagDropActor(existing.Actor, capture.Actor) &&
                    string.Equals(existing.CanonicalDropId, capture.CanonicalDropId,
                        StringComparison.Ordinal) &&
                    string.Equals(existing.ItemId, capture.ItemId, StringComparison.Ordinal) &&
                    existing.Value == capture.Value;

            PruneConfirmedBagDropSettlements(state, Time.realtimeSinceStartup);
            if (state.ConfirmedBagDropSettlements.Count >=
                MaxConfirmedBagDropSettlements)
                EvictOldestConfirmedBagDropSettlement(state);

            state.ConfirmedBagDropSettlements.Add(key,
                new ConfirmedBagDropSettlement
                {
                    Key = key,
                    RuntimeState = state,
                    ActorSteamId = capture.ActorSteamId,
                    Actor = capture.Actor,
                    Session = capture.Session,
                    RequesterLifetime = capture.RequesterLifetime,
                    Lifetime = capture.Lifetime,
                    OperationScope = capture.OperationScope,
                    Lease = capture.Lease,
                    ReportDropId = capture.ReportDropId,
                    CanonicalDropId = capture.CanonicalDropId,
                    AliasDropIds = (string[])capture.AliasDropIds.Clone(),
                    NativeCopy = capture.NativeCopy,
                    ItemId = capture.ItemId,
                    Value = capture.Value,
                    ConfirmedAt = Time.realtimeSinceStartup
                });
            return true;
        }

        private bool IsConfirmedBagDropSettlementCapturePassivelyCurrent(
            ConfirmedBagDropSettlementCapture capture,
            DropClaimRuntimeState expectedState,
            DropClaimTable expectedClaims,
            DropIdentityLifetimeState<DropResGameObject> expectedLifetime,
            object expectedLease,
            string expectedKey,
            HashSet<string> removedAliases)
        {
            bool actorCurrent = capture?.Actor != null &&
                SteamIdCharacterResolver.TryResume(
                    capture.Actor, out SteamIdCharacterHandle currentActor,
                    out CharacterHandleFailure _) && currentActor != null &&
                currentActor.SteamId == capture.ActorSteamId;
            if (capture == null || expectedState == null || expectedClaims == null ||
                expectedLifetime == null || expectedLease == null ||
                removedAliases == null ||
                !IsHost || !IsOnline || !IsSyncEnabled ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !ReferenceEquals(dropClaimRuntimeState, expectedState) ||
                !ReferenceEquals(expectedState.HostClaims, expectedClaims) ||
                !ReferenceEquals(dropIdentityLifetime, expectedLifetime) ||
                !ReferenceEquals(dropIdentityLease, expectedLease) ||
                !ReferenceEquals(capture.Lifetime, expectedLifetime) ||
                !ReferenceEquals(capture.Lease, expectedLease) ||
                !expectedLifetime.IsCurrentLease(this, expectedLease) ||
                !expectedLifetime.IsCurrentScope(capture.OperationScope) ||
                !IsDropIdentityOperationPinsCurrent(capture.OperationScope) ||
                !ReferenceEquals(capture.OperationScope?.Session, capture.Session) ||
                !ReferenceEquals(capture.OperationScope?.SessionTransport,
                    SteamP2PManager.Instance) ||
                !ReferenceEquals(
                    (capture.OperationScope?.SessionTransport as SteamP2PManager)
                        ?.WorldEntryAdmissionSession,
                    capture.Session) ||
                !IsDropClaimRequesterLifetimeCurrent(
                    capture.ActorSteamId, capture.RequesterLifetime) ||
                capture.Actor == null || capture.Actor.SteamId != capture.ActorSteamId ||
                !actorCurrent ||
                capture.Session == null || capture.ActorSteamId == 0UL ||
                !string.Equals(capture.ItemId, capture.NativeCopy?.id,
                    StringComparison.Ordinal) || capture.Value != 1 ||
                capture.NativeCopy?.value != capture.Value ||
                !DropClaimPolicy.IsSaneClaimId(capture.ReportDropId) ||
                !DropClaimPolicy.IsSaneClaimId(capture.CanonicalDropId) ||
                !expectedClaims.HasTombstone(new[] { capture.CanonicalDropId }))
                return false;

            if (capture.AliasDropIds == null ||
                capture.AliasDropIds.Length != removedAliases.Count)
                return false;
            for (int i = 0; i < capture.AliasDropIds.Length; i++)
            {
                string alias = capture.AliasDropIds[i];
                if (!DropClaimPolicy.IsSaneClaimId(alias) ||
                    !removedAliases.Contains(alias) ||
                    !removedDropNetIds.Contains(alias) ||
                    dropsByNetId.ContainsKey(alias))
                    return false;
            }

            if (expectedState.ConfirmedBagDropSettlements.TryGetValue(
                    expectedKey, out ConfirmedBagDropSettlement existing))
                return existing != null &&
                    ReferenceEquals(existing.RuntimeState, expectedState) &&
                    ReferenceEquals(existing.Session, capture.Session) &&
                    SameBagDropActor(existing.Actor, capture.Actor) &&
                    string.Equals(existing.CanonicalDropId,
                        capture.CanonicalDropId, StringComparison.Ordinal) &&
                    string.Equals(existing.ItemId, capture.ItemId,
                        StringComparison.Ordinal) &&
                    existing.Value == capture.Value;
            return true;
        }

        private static void PruneConfirmedBagDropSettlements(
            DropClaimRuntimeState state, float now)
        {
            if (state?.ConfirmedBagDropSettlements == null) return;
            var expired = new List<string>();
            foreach (KeyValuePair<string, ConfirmedBagDropSettlement> entry in
                     state.ConfirmedBagDropSettlements)
                if (entry.Value == null || now - entry.Value.ConfirmedAt >
                    ConfirmedBagDropSettlementLifetimeSeconds)
                    expired.Add(entry.Key);
            foreach (string key in expired)
                state.ConfirmedBagDropSettlements.Remove(key);
        }

        private static void EvictOldestConfirmedBagDropSettlement(
            DropClaimRuntimeState state)
        {
            if (state?.ConfirmedBagDropSettlements == null ||
                state.ConfirmedBagDropSettlements.Count < MaxConfirmedBagDropSettlements)
                return;
            string oldestKey = null;
            float oldestAt = float.MaxValue;
            foreach (KeyValuePair<string, ConfirmedBagDropSettlement> entry in
                     state.ConfirmedBagDropSettlements)
                if (entry.Value == null || entry.Value.ConfirmedAt < oldestAt)
                {
                    oldestKey = entry.Key;
                    oldestAt = entry.Value?.ConfirmedAt ?? float.MinValue;
                }
            if (oldestKey != null)
                state.ConfirmedBagDropSettlements.Remove(oldestKey);
        }

        // Phase D decision 76: runs the game's own overhead carry once for a granted carry claim and reports whether
        // it carried. Set by the mod-only patch layer, which owns the bypass permit. Null in portable builds, so a
        // grant is declined there.
        internal static Func<DropResGameObject, WorldGameObject, bool> CarryAwardRunner { get; private set; }

        internal static void BindCarryAwardRunner(Func<DropResGameObject, WorldGameObject, bool> runner) =>
            CarryAwardRunner = runner;

        private sealed class PendingDropClaim
        {
            internal DropResGameObject Drop;
            internal WorldGameObject Player;
            internal MainGame Game;
            internal GameSave Save;
            internal SteamP2PManager Transport;
            internal Item Item;
            internal Item PlayerData;
            internal ActorOperationSessionBinding Session;
            internal DropIdentityLifetimeState<DropResGameObject> Lifetime;
            internal string ItemId;
            internal int Value;
            // d-wgo7a: the count this claim asks for. A whole-stack claim has Count == Value.
            internal int Count;
            // d-wgo7b: the claimant's room for this drop, as the request states it. Whole claims state no bound.
            internal int Capacity = int.MaxValue;
            internal ulong Attempt;
            internal readonly List<string> Ids = new List<string>();
            internal float RequestedAt;
            // Phase D decision 76: an overhead carry claim. Its grant runs the native carry, not CollectDrop.
            internal bool Carry;
            internal bool PartialPlacementApplied;
            internal int PartialAppliedCount;
            internal bool PartialRemainderApplied;
            internal bool PartialSourceWasWholeCollect;
            internal bool MemberPartialSettlementRetired;
            // Phase D d-drop3: the outcome window. It opens at the first timed-out request and stays open for
            // DropOutcomePolicy.QueryWindowSeconds; a negative time means not yet.
            internal float QueryStartedAt = -1f;
            internal float LastQueryAt = -1f;
        }

        // One claim waiting in the host's round, with everything that must
        // still hold when the round is decided: the same session, drop
        // lifetime and sync lifecycle, and the same host drop object. Local
        // is set for the host's own pickup, which gets no network reply.
        private sealed class DropClaimRoundEntry
        {
            internal ulong Requester;
            internal ulong Attempt;
            internal IList<string> ReplyIds;
            internal IList<string> CanonicalIds;
            internal DropResGameObject Drop;
            internal string ItemId;
            internal int Value;
            internal int Count;
            internal int Capacity;
            internal ActorOperationSessionBinding Session;
            internal DropIdentityLifetimeState<DropResGameObject> Lifetime;
            internal object SequenceOperation;
            internal object RequesterLifetime;
            internal PendingDropClaim Local;
        }

        // A pickup request held while the item hold is on: what it was admitted with. Replay re-checks the session,
        // the requester's and the drop identity's lifetimes, then the live gates, and only then decides.
        private sealed class HeldPickupRequest
        {
            internal ulong Sender;
            internal ulong Attempt;
            internal IList<string> ReplyIds;
            internal string ItemId;
            internal int Value;
            internal float X;
            internal float Y;
            internal float Z;
            internal int Count;
            internal int Capacity;
            internal ActorOperationSessionBinding Session;
            internal object RequesterLifetime;
            internal DropIdentityLifetimeState<DropResGameObject> Lifetime;
        }

        internal bool TryLocalDropCollectionClaim(DropResGameObject drop, WorldGameObject player) =>
            TryLocalDropClaim(drop, player, drop == null || drop.res == null ? 0 : drop.res.value, int.MaxValue);

        // d-wgo7c: the native intercept's partial claim. Count is what the claimant can take; capacity is its room.
        internal void TryLocalPartialDropClaim(DropResGameObject drop, WorldGameObject player, int available) =>
            TryLocalDropClaim(drop, player, available, available);

        // d-wgo7c: true while the native partial branch is intercepted (online sync). Offline, the native branch runs.
        internal bool PartialPickupIntercepts => IsSyncEnabled && IsOnline;

        // d-wgo7c: the native intercept's decision for CheckDrop. True when the native branch may run; false when a partial
        // claim was asked for (0 < available < value), in which case nothing is taken natively until the grant.
        internal bool NativePartialPickupMayRun(DropResGameObject drop, WorldGameObject collector, int available)
        {
            if (!PartialPickupIntercepts || drop == null || drop.res == null || collector == null) return true;
            if (!DropClaimPolicy.DropPartialIntercept.Applies(available, drop.res.value, drop.res.is_tech_point)) return true;
            TryLocalPartialDropClaim(drop, collector, available);
            return false;
        }

        private bool TryLocalDropClaim(DropResGameObject drop, WorldGameObject player, int count, int capacity)
        {
            // Preserve native pickup behavior only for an explicitly offline
            // or disabled sync path. Once online sync is active, failure to
            // capture the authenticated identity lifetime must fail closed.
            if (!IsSyncEnabled || !IsOnline) return true;
            // Phase A SAVECUT: the host's own pickup is one more decision of the round, so it waits until the item hold
            // is off and no held request is ahead of it. Refused, the drop stays and the player picks it up again.
            if (IsHost && (SaveCutItemHold.IsHolding || HasHeldPickups())) return false;
            if (!EnsureDropIdentityLifetimeCurrent()) return false;
            if (!IsUsableDrop(drop) || !IsCurrentDropCollector(player)) return false;
            List<string> ids = CollectKnownClaimIds(drop);
            if (ids.Count == 0) return false;
            if (AnyKnownDropRemoved(ids))
            {
                RemoveTrackedDrop(ids[0], drop);
                FinalizeDropRemoval(drop, removeFromDropsList: true);
                return false;
            }
            if (FindPendingDropClaim(ids) != null || IsDropClaimRecentlyDenied(ids)) return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session)) return false;
            if (nextDropClaimAttempt == ulong.MaxValue) return false;
            var claim = new PendingDropClaim
            {
                Drop = drop, Player = player, Game = MainGame.me, Save = MainGame.me?.save, Transport = transport,
                Item = drop.res, ItemId = drop.res.id, Value = drop.res.value,
                PlayerData = player.data, Session = session,
                Lifetime = dropIdentityLifetime,
                Attempt = ++nextDropClaimAttempt, RequestedAt = Time.realtimeSinceStartup,
                Count = count, Capacity = capacity
            };
            claim.Ids.AddRange(ids);
            if (!CanAwardClaim(claim)) return false;
            if (IsHost)
            {
                // Decision W-D4: the host's own pickup is bound too. Refused, nothing is queued and the drop stays.
                if (!IsClaimantInDropReach(LocalSteamId(), player, drop)) return false;
                // The host's own pickup is one more contender of the round.
                // Awarding it here would let the host win every drop it
                // reaches for, because its claim never crosses the network.
                Vector3 pos = GetDropPosition(drop);
                if (TryQueueHostDropClaim(LocalSteamId(), claim.Attempt, ids, ids, drop,
                        claim.ItemId, claim.Value, pos.x, pos.y, pos.z, session, claim, null, claim.Count, claim.Capacity))
                    for (int i = 0; i < ids.Count; i++) pendingDropClaims[ids[i]] = claim;
                else RememberDropClaimDenial(ids, claim.RequestedAt);
                return false;
            }
            // Save-loaded drops can receive a local ID before the first full
            // inventory baseline. Publish that binding before requesting it;
            // both frames use the same reliable channel to the host.
            if (ids[0].StartsWith(LocalSteamId().ToString(CultureInfo.InvariantCulture) + ":", StringComparison.Ordinal))
                NotifyLocalDropCreated(drop);
            if (!CanAwardClaim(claim)) return false;
            for (int i = 0; i < ids.Count; i++) pendingDropClaims[ids[i]] = claim;
            SendDropClaimRequest(transport, claim);
            return false;
        }

        private static bool IsCurrentDropCollector(WorldGameObject player)
        {
            if (player == null || player.is_dead || MainGame.me == null) return false;
            if (ReferenceEquals(MainGame.me.player, player)) return true;
            var local = LocalCoopManager.Instance;
            return local != null && local.IsLocalCoopEnabled &&
                (ReferenceEquals(player, local.Player1?.wgo) || ReferenceEquals(player, local.Player2?.wgo));
        }

        private bool CanAwardClaim(PendingDropClaim claim)
        {
            if (!IsClaimStateCurrent(claim)) return false;
            if (!ReferenceEquals(SteamP2PManager.Instance, claim.Transport) ||
                claim.Transport?.TryGetStateReceiverSession(out var current) != true ||
                !ReferenceEquals(current, claim.Session) || !IsClaimStateCurrent(claim)) return false;
            // CollectDrop marks removed before AddToInventory and ignores its
            // return value. Capacity can change during the network round trip.
            bool capacity = claim.PlayerData != null && (IsPartialClaim(claim)
                ? claim.PlayerData.CanAddCount(claim.ItemId, true, true) >= claim.Count
                : claim.PlayerData.CanAddItem(claim.Item));
            return capacity && IsClaimStateCurrent(claim);
        }

        private bool IsClaimStateCurrent(PendingDropClaim claim)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsOnline || claim == null ||
                !ReferenceEquals(dropIdentityLifetime, claim.Lifetime) ||
                !ReferenceEquals(MainGame.me, claim.Game) ||
                !ReferenceEquals(SteamP2PManager.Instance, claim.Transport) ||
                !ReferenceEquals(MainGame.me?.save, claim.Save) || !IsCurrentDropCollector(claim.Player) ||
                !IsUsableDrop(claim.Drop) || !ReferenceEquals(claim.Item, claim.Drop.res) ||
                claim.Drop.res.id != claim.ItemId || claim.Drop.res.value != claim.Value ||
                !ReferenceEquals(claim.Player.data, claim.PlayerData) || AnyKnownDropRemoved(claim.Ids))
                return false;
            return true;
        }

        // Phase D d-save1b2: the host's receipt for a drop collect, written before the collect applies. The glue binds it;
        // an unbound hook refuses (fail closed). Arguments: the canonical drop id, its rank ordinal and the winner.
        private static Func<string, uint, ulong, bool> dropCollectReceipt;

        internal static void BindDropCollectReceipt(Func<string, uint, ulong, bool> receipt) => dropCollectReceipt = receipt;

        // d-wgo7b: the host's partial receipt. The check is read only and the write records the partial row and the drop's
        // remainder reservation together. Unbound in portable builds and in a game whose campaign is not bound: the host
        // then refuses every partial collect.
        // The arguments: row key, drop id, ordinal, winner, item id, count, remaining and attempt.
        private static Func<string, string, uint, ulong, string, int, int, ulong, bool> dropPartialReceiptCheck;
        private static Func<string, string, uint, ulong, string, int, int, ulong, bool> dropPartialReceipt;

        internal static void BindDropPartialReceipt(Func<string, string, uint, ulong, string, int, int, ulong, bool> check, Func<string, string, uint, ulong, string, int, int, ulong, bool> record)
        {
            dropPartialReceiptCheck = check;
            dropPartialReceipt = record;
        }

        // Phase D d-drop3. The host's reservation row (drop id, ordinal, winner, item id, value), written before a grant is
        // answered, and its release (drop id, winner), written before an unawarded grant is forgotten. The member's
        // applied-award receipt (drop id, attempt, item id, value), written before the award is applied, its removal, and
        // its lookup. Each hook is unbound in portable builds and refuses, so nothing is granted, released or applied.
        private static Func<string, uint, ulong, string, int, bool> dropReservationReceipt;
        private static Func<string, ulong, bool> dropReleaseReceipt;
        private static Func<string, ulong, string, int, bool> memberAwardWrite;
        private static Func<string, ulong, bool> memberAwardRemove;
        private static Func<string, ulong, bool> memberAwardHeld;
        private static Func<List<MemberAwardReceipt>> memberAwardList;
        // P2A-S30: forgets the receipts written in another host session than the current one.
        private static Func<bool> memberAwardForgetOtherSessions;
        // Cheap, no-store-read identity used only to detect a changed current award binding.
        private static Func<ActorOperationSessionBinding, object> memberAwardBindingIdentity;
        private static Func<string, DropRowFacts> dropRowFacts;
        // Phase D d-drop3 (orchestrator note DO): the host's open reservation rows, restored ones included.
        private static Func<List<DropReservationRow>> dropOpenReservations;

        internal static void BindDropReservationReceipts(Func<string, uint, ulong, string, int, bool> reserve,
            Func<string, ulong, bool> release, Func<string, DropRowFacts> rows, Func<List<DropReservationRow>> open)
        {
            dropReservationReceipt = reserve;
            dropReleaseReceipt = release;
            dropRowFacts = rows;
            dropOpenReservations = open;
        }

        // P2A-S30: write, held and list act on the receipts of the current host session only (the hook stamps each receipt
        // with its session epoch), so a receipt of an earlier session is never matched against a claim of this one.
        internal static void BindMemberAwardReceipts(Func<string, ulong, string, int, bool> write,
            Func<string, ulong, bool> remove, Func<string, ulong, bool> held, Func<List<MemberAwardReceipt>> list,
            Func<bool> forgetOtherSessions = null,
            Func<ActorOperationSessionBinding, object> bindingIdentity = null)
        {
            memberAwardWrite = write;
            memberAwardRemove = remove;
            memberAwardHeld = held;
            memberAwardList = list;
            memberAwardForgetOtherSessions = forgetOtherSessions;
            memberAwardBindingIdentity = bindingIdentity;
        }

        // The canonical id of a drop: its smallest sane id, the one the receipts and rows are keyed by.
        internal static string CanonicalDropId(IList<string> ids)
        {
            string dropId = null;
            if (ids == null) return null;
            for (int i = 0; i < ids.Count; i++)
                if (DropClaimPolicy.IsSaneClaimId(ids[i]) && (dropId == null || string.CompareOrdinal(ids[i], dropId) < 0))
                    dropId = ids[i];
            return dropId;
        }

        /// <summary>
        /// Records the collect of <paramref name="drop"/> to <paramref name="winnerSteamId"/> in the host's receipts and
        /// remembers the drop in the claim book. False (nothing applied) when no receipt is written.
        /// </summary>
        private bool TryRecordDropCollectReceipt(
            DropResGameObject drop,
            ulong winnerSteamId,
            Func<bool> isCurrent = null)
        {
            Func<string, uint, ulong, bool> receipt = dropCollectReceipt;
            if (receipt == null || drop == null || winnerSteamId == 0UL ||
                !EnsureDropIdentityLifetimeCurrent() ||
                !TryGetDropRankOrdinal(drop, out ulong ordinal) ||
                ordinal > uint.MaxValue) return false;
            DropClaimRuntimeState state = dropClaimRuntimeState;
            DropClaimTable claims = hostDropClaims;
            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            object lease = dropIdentityLease;
            Item item = drop.res;
            string itemId = item?.id;
            int value = item?.value ?? 0;
            bool Current()
            {
                if (state == null || claims == null || lifetime == null || lease == null ||
                    !ReferenceEquals(dropClaimRuntimeState, state) ||
                    !ReferenceEquals(hostDropClaims, claims) ||
                    !ReferenceEquals(claims, state.HostClaims) ||
                    !ReferenceEquals(dropIdentityLifetime, lifetime) ||
                    !ReferenceEquals(dropIdentityLease, lease) ||
                    !lifetime.IsCurrentLease(this, lease) ||
                    drop == null || item == null ||
                    !ReferenceEquals(drop.res, item) ||
                    !string.Equals(item?.id, itemId, StringComparison.Ordinal) ||
                    item?.value != value)
                    return false;
                try { return isCurrent == null || isCurrent(); }
                catch (Exception) { return false; }
            }
            if (!Current()) return false;

            string dropId = null;
            foreach (string id in CollectKnownClaimIds(drop))
            {
                if (DropClaimPolicy.IsSaneClaimId(id) && (dropId == null || string.CompareOrdinal(id, dropId) < 0))
                    dropId = id;
            }
            if (dropId == null || !Current() ||
                !receipt(dropId, (uint)ordinal, winnerSteamId) || !Current())
                return false;
            claims.RememberCollected(new[] { dropId });
            return Current();
        }

        private bool TryReserveAcceptedDropReceipt(DropResGameObject drop, ulong winnerSteamId)
        {
            Func<string, uint, ulong, string, int, bool> reserve = dropReservationReceipt;
            if (reserve == null || drop == null || drop.res == null || winnerSteamId == 0UL ||
                !TryGetDropRankOrdinal(drop, out ulong ordinal) || ordinal == 0UL || ordinal > uint.MaxValue)
                return false;
            string dropId = CanonicalDropId(CollectKnownClaimIds(drop));
            return dropId != null && reserve(dropId, (uint)ordinal, winnerSteamId, drop.res.id, drop.res.value);
        }

        private bool TryReleaseAcceptedDropReceipt(DropResGameObject drop, ulong winnerSteamId)
        {
            Func<string, ulong, bool> release = dropReleaseReceipt;
            string dropId = CanonicalDropId(CollectKnownClaimIds(drop));
            return dropId != null && release != null && release(dropId, winnerSteamId);
        }

        private bool IsDropPlacementCurrent(PendingDropClaim claim)
            => IsDropPlacementCurrent(claim, claim?.Value ?? 0);

        private bool IsDropPlacementCurrent(PendingDropClaim claim, int expectedValue)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || claim == null || !IsOnline ||
                !ReferenceEquals(dropIdentityLifetime, claim.Lifetime) ||
                !ReferenceEquals(MainGame.me, claim.Game) || !ReferenceEquals(MainGame.me?.save, claim.Save) ||
                !ReferenceEquals(SteamP2PManager.Instance, claim.Transport) ||
                !ReferenceEquals(claim.Player?.data, claim.PlayerData) || !IsCurrentDropCollector(claim.Player) ||
                claim.Drop == null || claim.Drop.res == null || !IsClaimItemCurrent(claim) ||
                claim.Drop.res.id != claim.ItemId || claim.Drop.res.value != expectedValue) return false;
            bool sessionOk = claim.Transport != null && claim.Transport.TryGetStateReceiverSession(out var session) &&
                ReferenceEquals(session, claim.Session) &&
                ReferenceEquals(dropIdentityLifetime, claim.Lifetime) &&
                ReferenceEquals(MainGame.me, claim.Game) && ReferenceEquals(MainGame.me?.save, claim.Save) &&
                ReferenceEquals(claim.Player?.data, claim.PlayerData) && IsCurrentDropCollector(claim.Player) &&
                IsClaimItemCurrent(claim) && claim.Drop.res.value == expectedValue;
            return sessionOk;
        }

        private static bool IsClaimItemCurrent(PendingDropClaim claim) =>
            claim?.Drop?.res != null &&
            (ReferenceEquals(claim.Drop.res, claim.Item) ||
             FirstBurialCertificateDrop.IsAuthorizedNativeReplacement(
                 claim.Drop, claim.Player, claim.Item, claim.Drop.res));

        private bool CanRestoreDropPlacement(PendingDropClaim claim) =>
            IsDropPlacementCurrent(claim) && claim.Drop != null && claim.Drop.res != null &&
            ReferenceEquals(claim.Drop.res, claim.Item);

        private bool TryRestoreFullSourceDrop(PendingDropClaim claim)
        {
            if (!CanRestoreDropPlacement(claim)) return false;
            claim.Drop.is_collected = false;
            if (!IsDropPlacementCurrent(claim)) return false;
            WorldMap.OnNewDropItem(claim.Item);
            return true;
        }

        private bool TryRestorePartialSourceDrop(PendingDropClaim claim, int applied)
        {
            int remaining = claim.Value - applied;
            if (remaining <= 0 || remaining >= claim.Value || !CanRestoreDropPlacement(claim)) return false;
            claim.Item.value = remaining;
            claim.Drop.RedrawStackCounter();
            if (!IsDropPlacementCurrent(claim, remaining)) return false;
            claim.Drop.is_collected = false;
            if (!IsDropPlacementCurrent(claim, remaining)) return false;
            WorldMap.OnNewDropItem(claim.Item);
            return true;
        }

        private bool IsExpectedDropPlacement(PendingDropClaim claim, WorldGameObject target, Item item)
        {
            if (!IsDropPlacementCurrent(claim) || target == null || item == null) return false;
            bool personalTarget = ReferenceEquals(target, claim.Player) &&
                ReferenceEquals(target.data, claim.PlayerData);
            bool hostCampTarget = IsHost && claim.ItemId == "refugee_happiness_item" &&
                target.custom_tag == "refugee_camp_progress_obj";
            return (personalTarget || hostCampTarget) && ReferenceEquals(item, claim.Drop.res) &&
                item.id == claim.ItemId && item.value == claim.Value;
        }

        private bool IsDropPlacementTarget(PendingDropClaim claim, WorldGameObject target)
        {
            if (claim == null || target == null) return false;
            if (ReferenceEquals(target, claim.Player)) return true;
            // The host alone applies the shared refugee-camp item to the camp progress object. A member's Harmony guard
            // deliberately suppresses that shared write, so its fake successful return is not placement evidence.
            return IsHost && claim.ItemId == "refugee_happiness_item" &&
                target.custom_tag == "refugee_camp_progress_obj";
        }

        /// <summary>
        /// Phase D d-drop3: restores the head's reservations as live grants to their winners. Each one answers the winner's
        /// own request as a duplicate and refuses every other claimant, so a drop reserved before a restart is not granted
        /// again.
        /// </summary>
        internal bool TryRestoreDurableReservations(IReadOnlyList<DropReservationRow> rows)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || rows == null) return false;
            bool restored = true;
            foreach (DropReservationRow row in rows)
            {
                string[] id = { row.DropId };
                if (state.HostClaims.TryGetLiveClaimIdentity(id, out ulong requester,
                        out string itemId, out int value))
                {
                    restored &= requester == row.Winner && itemId == row.ItemId && value == row.Value;
                    continue;
                }
                restored &= state.HostClaims.RestoreReservation(row.Winner, row.DropId, row.ItemId, row.Value);
            }
            return restored;
        }

        /// <summary>Phase D d-save1b2: the restored receipts of the head, remembered by the host's claim book.</summary>
        internal bool TryRestoreDurableCollectedDrops(IReadOnlyList<string> dropIds)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            return state != null && dropIds != null && state.HostClaims.RememberCollected(new List<string>(dropIds));
        }

        private bool ApplyAcceptedDropAward(PendingDropClaim claim)
        {
            if (!CanAwardClaim(claim)) return false;
            if (IsPartialClaim(claim)) return IsHost ? ApplyAcceptedPartialDropAward(claim) : ApplyMemberPartialAward(claim);
            // Reserve before invoking native code. CollectDrop sets is_collected before AddToInventory and ignores the
            // insertion result, so only the paired Harmony frame below may settle this reservation as Collected.
            bool hostReservation = IsHost;
            if (hostReservation && !TryReserveAcceptedDropReceipt(claim.Drop, LocalSteamId())) return false;
            if (!IsDropPlacementCurrent(claim))
            {
                if (hostReservation && CanRestoreDropPlacement(claim)) TryReleaseAcceptedDropReceipt(claim.Drop, LocalSteamId());
                return false;
            }
            DropResGameObject previousDrop = acceptedAwardDrop;
            WorldGameObject previousPlayer = acceptedAwardPlayer;
            acceptedAwardDrop = claim.Drop;
            acceptedAwardPlayer = claim.Player;
            bool personal = claim.ItemId != "refugee_happiness_item";
            DropPlacementFrame frame = DropPlacementFrame.Begin(claim.Game, claim.Save, claim.Session, claim.Lifetime,
                claim.Drop, claim.Player, claim.PlayerData, claim.ItemId, claim.Value, personal,
                () => IsDropPlacementCurrent(claim), () => CanRestoreDropPlacement(claim),
                (target, item) => IsExpectedDropPlacement(claim, target, item),
                target => IsDropPlacementTarget(claim, target),
                () => claim.PlayerData.GetItemsCount(claim.ItemId, true),
                trackEmptyBag: !IsHost && claim.Value == 1 &&
                    claim.Drop.res?.is_bag == true);
            DropPlacementOutcome outcome;
            int measuredPartial = 0;
            bool hasMeasuredPartial = false;
            FirstBurialCertificateDrop.PlacementScope certificateScope =
                FirstBurialCertificateDrop.BeginPlacementScope(claim.Drop, claim.Player, claim.Item);
            try
            {
                try
                {
                    try { claim.Drop.CollectDrop(claim.Player); }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning($"{LogPrefix} Native pickup threw for '{claim.ItemId}' ({ex.GetType().Name}: {ex.Message}); judging its observed placement.");
                    }
                    outcome = frame.Decide();
                    hasMeasuredPartial = frame.TryGetUnambiguousPartialCount(out measuredPartial) &&
                        measuredPartial > 0 && measuredPartial < claim.Value && measuredPartial <= claim.Count;
                }
                finally
                {
                    frame.End();
                    acceptedAwardDrop = previousDrop;
                    acceptedAwardPlayer = previousPlayer;
                }

                if (hasMeasuredPartial && IsDropPlacementCurrent(claim))
                {
                    // Native CollectDrop can report an inconclusive insertion after adding a measurable part of a full
                    // stack. Settle that exact amount through the same partial receipt and wire path as a requested partial.
                    return IsHost
                        ? ApplyAcceptedMeasuredPartialAward(claim, measuredPartial, wholeCollect: true)
                        : ApplyMemberMeasuredPartialAward(claim, CanonicalDropId(claim.Ids), measuredPartial, wholeCollect: true);
                }

                if (outcome != DropPlacementOutcome.Placed)
                {
                if (hostReservation && CanRestoreDropPlacement(claim))
                    TryReleaseAcceptedDropReceipt(claim.Drop, LocalSteamId());
                bool restored = false;
                if (IsHost && frame.TryGetUnambiguousPartialCount(out int applied) &&
                    claim.Value > applied)
                {
                    // A plain inventory add may be refused after accepting only part of the stack. Preserve that exact
                    // observed effect and put just the remainder back, checking the pinned lifetime again after redraw.
                    restored = TryRestorePartialSourceDrop(claim, applied);
                }
                else if (frame.MayRestore && ReferenceEquals(claim.Drop.res, claim.Item))
                    restored = TryRestoreFullSourceDrop(claim);
                else if (outcome == DropPlacementOutcome.Unclear)
                    restored = false;
                if (outcome == DropPlacementOutcome.Unclear)
                    CoopMod.Logger.LogWarning(restored
                        ? $"{LogPrefix} Pickup '{claim.ItemId}' had an ambiguous native insertion; its source drop was restored in the current world, allowing a rare duplicate rather than losing the item."
                        : $"{LogPrefix} Pickup '{claim.ItemId}' became stale before source-drop recovery; the replacement world was left untouched.");
                    return false;
                }

            // The outer CollectDrop postfix is intentionally suppressed while the frame is open. On a successful placement
            // it is safe to settle and announce now; this also covers a native throw after AddToInventory returned true.
                if (!IsDropPlacementCurrent(claim)) return true;
                if (!IsHost && claim.Value == 1 && claim.Drop.res?.is_bag == true &&
                    frame.TryGetNewEmptyBagRoot(
                        out Item insertedBag, out bool rootSecondary,
                        out ushort rootIndex))
                {
                    string reportDropId = GetKnownDropNetId(claim.Drop);
                    Func<ActorOperationSessionBinding, string, WorldGameObject,
                        Item, Item, bool, ushort, bool> recorder =
                        localBagAcquisitionRecorder;
                    try
                    {
                        recorder?.Invoke(claim.Session, reportDropId, claim.Player,
                            claim.PlayerData, insertedBag, rootSecondary, rootIndex);
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning(
                            $"{LogPrefix} Could not stage a native bag acquisition witness: {ex.Message}");
                    }
                }
                if (!IsDropPlacementCurrent(claim)) return true;
                if (hostReservation && !TryRecordDropCollectReceipt(
                        claim.Drop, LocalSteamId(), () => IsDropPlacementCurrent(claim)))
                {
                    if (!IsDropPlacementCurrent(claim)) return true;
                // Placement already happened. Keep this runtime's claim book closed even if the append refused; the saved
                // reservation expires on load under Q1/A4, so it cannot deny a later world lifetime.
                    DropClaimRuntimeState state = dropClaimRuntimeState;
                    string id = CanonicalDropId(claim.Ids);
                    if (state != null && id != null) state.HostClaims.RememberCollected(new[] { id });
                    CoopMod.Logger.LogWarning($"{LogPrefix} Pickup '{claim.ItemId}' placed, but its Collected receipt append failed; retaining the session reservation.");
                }
                if (!IsDropPlacementCurrent(claim)) return true;
                NotifyLocalDropCollected(claim.Drop);
                return true;
            }
            finally
            {
                FirstBurialCertificateDrop.EndPlacementScope(certificateScope);
            }
        }

        private bool ApplyAcceptedMeasuredPartialAward(PendingDropClaim claim, int taken, bool wholeCollect)
        {
            string netId = CanonicalDropId(claim?.Ids);
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || netId == null || taken <= 0 || taken >= claim.Value ||
                taken > claim.Count || !IsDropPlacementCurrent(claim)) return false;
            claim.PartialAppliedCount = taken;
            claim.PartialPlacementApplied = true;
            claim.PartialSourceWasWholeCollect = wholeCollect;
            state.PendingPartialSettlements[netId] = claim;
            if (!claim.PartialRemainderApplied)
            {
                if (!IsDropPlacementCurrent(claim)) return true;
                if (wholeCollect)
                {
                    if (!TryRestorePartialSourceDrop(claim, taken)) return true;
                }
                else
                {
                    claim.PartialRemainderApplied = true;
                    ReducePartialDrop(claim.Drop, taken);
                }
                claim.PartialRemainderApplied = true;
            }
            if (!IsDropPlacementCurrent(claim, claim.Value - taken)) return true;
            if (!TryFinishAcceptedPartialDropAward(claim, netId, LocalSteamId(), claim.Value - taken)) return true;
            return true;
        }

        // Phase D d-drop3: the host records the reservation of a remote grant. The row carries the drop, its rank ordinal,
        // the winner, the item and the value. A repeat for the same winner is accepted without a second row.
        private bool TryReserveHostGrant(DropClaimRoundEntry entry)
        {
            Func<string, uint, ulong, string, int, bool> reserve = dropReservationReceipt;
            string dropId = CanonicalDropId(entry?.CanonicalIds);
            if (reserve == null || dropId == null || entry.Drop == null || string.IsNullOrEmpty(entry.ItemId) ||
                entry.Value <= 0 || !TryGetDropRankOrdinal(entry.Drop, out ulong ordinal) || ordinal > uint.MaxValue)
                return false;
            return reserve(dropId, (uint)ordinal, entry.Requester, entry.ItemId, entry.Value);
        }

        // Phase D d-drop3: an unawarded grant is released in the host's records before the claim book forgets it. True when
        // no grant of this attempt stands, or when its release is recorded. A release the host cannot record keeps the grant.
        private bool ReleaseHostGrantDurably(ulong requester, ulong attempt, IList<string> ids)
        {
            DropClaimTable book = hostDropClaims;
            if (book == null || !book.IsGrantOf(requester, attempt, ids)) return true;
            Func<string, ulong, bool> release = dropReleaseReceipt;
            string dropId = CanonicalDropId(ids);
            return dropId != null && release != null && release(dropId, requester);
        }

        // Phase D d-drop3: a member applies a granted claim only after its applied-award receipt is written. A failed apply
        // removes the receipt again, so a receipt never names an award that was not applied. The host applies its own.
        private bool TryApplyMemberAward(PendingDropClaim claim)
        {
            if (IsHost) return ApplyAcceptedDropAward(claim);
            string dropId = CanonicalDropId(claim.Ids);
            if (TryFindMemberPartialSettlement(dropId, claim?.Attempt ?? 0UL, out PendingDropClaim settlement))
            {
                // The native insertion already produced a known positive count. Never run it again, even when a duplicate
                // grant arrives before the durable receipt rewrite can be retried.
                if (ReferenceEquals(settlement, claim)) TryResumeMemberPartialSettlement(settlement, dropId);
                return true;
            }
            Func<string, ulong, string, int, bool> write = memberAwardWrite;
            if (dropId == null || write == null || !CanAwardClaim(claim)) return false;
            // A failed callback may have committed before returning false. Keep the cheap hint armed until the next
            // validated list read establishes that there is no receipt to reconcile.
            hasUnreconciledHeldAwards = true;
            if (!write(dropId, claim.Attempt, claim.ItemId,
                    IsPartialClaim(claim) ? claim.Count : claim.Value)) return false;
            if (!CanAwardClaim(claim))
            {
                memberAwardRemove?.Invoke(dropId, claim.Attempt);
                return false;
            }
            if (ApplyAcceptedDropAward(claim)) return true;
            memberAwardRemove?.Invoke(dropId, claim.Attempt);
            return false;
        }

        private bool TryFindMemberAward(string dropId, ulong attempt, out MemberAwardReceipt receipt)
        {
            receipt = default(MemberAwardReceipt);
            if (TryFindMemberPartialSettlement(dropId, attempt, out PendingDropClaim settlement))
            {
                receipt = new MemberAwardReceipt(dropId, attempt, settlement.ItemId, settlement.PartialAppliedCount);
                return true;
            }
            Func<List<MemberAwardReceipt>> list = memberAwardList;
            List<MemberAwardReceipt> held;
            try { held = list?.Invoke(); }
            catch (Exception) { return false; }
            if (dropId == null || held == null) return false;
            if (ContainsAttemptedAward(held)) hasUnreconciledHeldAwards = true;
            foreach (MemberAwardReceipt entry in held)
                if (entry.DropId == dropId && (entry.Attempt == attempt || entry.Attempt == 0UL))
                {
                    receipt = entry;
                    return true;
                }
            return false;
        }

        private bool HoldsMemberAward(IList<string> ids, ulong attempt)
        {
            Func<string, ulong, bool> held = memberAwardHeld;
            string dropId = CanonicalDropId(ids);
            return dropId != null && (TryFindMemberPartialSettlement(dropId, attempt, out _) ||
                held != null && (held(dropId, attempt) || held(dropId, 0UL)));
        }

        private static string MemberPartialSettlementKey(string dropId, ulong attempt) =>
            dropId == null || attempt == 0UL ? null : PartialRowKey(dropId, attempt);

        private bool TryFindMemberPartialSettlement(string dropId, ulong attempt, out PendingDropClaim claim)
        {
            claim = null;
            Dictionary<string, PendingDropClaim> settlements = dropClaimRuntimeState?.PendingMemberPartialSettlements;
            string key = MemberPartialSettlementKey(dropId, attempt);
            return key != null && settlements != null && settlements.TryGetValue(key, out claim);
        }

        private bool TryFindMemberPartialSettlementForDrop(string dropId, out PendingDropClaim claim)
        {
            claim = null;
            Dictionary<string, PendingDropClaim> settlements = dropClaimRuntimeState?.PendingMemberPartialSettlements;
            if (dropId == null || settlements == null) return false;
            foreach (PendingDropClaim entry in settlements.Values)
                if (entry != null && CanonicalDropId(entry.Ids) == dropId)
                {
                    claim = entry;
                    return true;
                }
            return false;
        }

        private void RemoveMemberPartialSettlement(PendingDropClaim claim, string dropId)
        {
            Dictionary<string, PendingDropClaim> settlements = dropClaimRuntimeState?.PendingMemberPartialSettlements;
            string key = MemberPartialSettlementKey(dropId, claim?.Attempt ?? 0UL);
            if (key != null && settlements != null && settlements.TryGetValue(key, out PendingDropClaim current) &&
                ReferenceEquals(current, claim)) settlements.Remove(key);
        }

        private void RetireMemberPartialSettlement(PendingDropClaim claim, string dropId)
        {
            if (claim == null) return;
            if (dropId != null && TryFindMemberPartialSettlement(dropId, claim.Attempt, out PendingDropClaim current) &&
                !ReferenceEquals(current, claim)) return;
            // Keep a scalar per-attempt receipt shadow so an old count can never be replayed or declined after its captured
            // actor/session/world expires. Release the native graph promptly; the containing identity session owns this token.
            claim.MemberPartialSettlementRetired = true;
            claim.Drop = null;
            claim.Player = null;
            claim.Game = null;
            claim.Save = null;
            claim.Transport = null;
            claim.Item = null;
            claim.PlayerData = null;
            claim.Session = null;
            claim.Lifetime = null;
        }

        // The frame of an outcome request or answer: the combat payload version, the sub-type, the sequence, then the body
        // starts with DropOutcomePolicy.WireVersion, the attempt and the ids.
        private byte[] OutcomeFrame(byte subType, ulong attempt, IList<string> ids, Action<BinaryWriter> tail,
            object sequenceOperation)
        {
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return null;
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion); writer.Write(subType); writer.Write(sequence);
                writer.Write(DropOutcomePolicy.WireVersion);
                writer.Write(attempt);
                if (ids != null)
                {
                    writer.Write((ushort)ids.Count);
                    for (int i = 0; i < ids.Count; i++) writer.Write(ids[i]);
                }
                tail?.Invoke(writer);
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return null;
                writer.Flush();
                return stream.ToArray();
            }
        }

        private void SendDropOutcomeQuery(SteamP2PManager transport, ulong attempt, IList<string> ids)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null) return;
            byte[] frame = OutcomeFrame(SubDropOutcomeQuery, attempt, ids, null, sequenceOperation);
            if (frame != null) transport.SendCombatSyncToHost(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        // d-wgo7b: the answer and the count it awards. A live grant is awarded at its record's count; a partial row is
        // awarded only to the winner of that exact attempt, and any other partial row answers Unknown.
        private DropOutcomeAnswer DecideOutcomeAnswerFor(ulong asker, ulong attempt, IList<string> ids, out int count)
        {
            count = 0;
            string dropId = CanonicalDropId(ids);
            Func<string, DropRowFacts> rows = dropRowFacts;
            DropClaimTable book = hostDropClaims;
            if (dropId == null || rows == null || book == null || asker == 0UL) return DropOutcomeAnswer.Unknown;
            DropRowFacts facts = rows(dropId);
            if (!facts.Judged) return DropOutcomeAnswer.Unknown;
            if (facts.State == DropOutcomePolicy.RowCollected)
                return DropOutcomePolicy.Decide(asker, true, false, 0UL, facts.State, facts.Winner);
            // The partial award of this exact attempt stands whatever holds the remainder now.
            DropRowFacts partialFacts = rows(PartialRowKey(dropId, attempt));
            if (partialFacts.Judged && DropPartialCollectPolicy.TryDecideAward(asker, attempt, partialFacts, out int partial))
            {
                count = partial;
                return DropOutcomeAnswer.AwardedToYou;
            }
            bool live = book.TryGetLiveClaimRequester(ids, out ulong holder);
            if (live)
            {
                if (holder != asker) return DropOutcomeAnswer.AwardedToOther;
                book.TryGetLiveClaimCount(ids, out count);
                return DropOutcomeAnswer.AwardedToYou;
            }
            return DropOutcomePolicy.Decide(asker, true, false, 0UL, facts.State, facts.Winner);
        }

        /// <summary>
        /// d-wgo7b, d-wgo7c. The winner's partial collect. A floor drop's collect reaches the host and that floor's occupants
        /// only, through the floor relay (FloorPartialRelay, bound with the floor registry). Any other drop is broadcast, as
        /// the whole collect is.
        /// </summary>
        internal void SendDropPartialCollectEvent(string netId, string itemId, ulong attempt, int taken, int remaining,
            float x, float y, float z)
            => SendDropPartialCollectEvent(netId, itemId, attempt, taken, remaining, x, y, z, null);

        internal void SendDropPartialCollectEvent(string netId, string itemId, ulong attempt, int taken, int remaining,
            float x, float y, float z, DropResGameObject drop)
        {
            if (!IsSyncEnabled || !IsOnline) return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null || !TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            byte[] frame = PartialCollectFrame(sequence, netId, itemId, attempt, taken, remaining, x, y, z);
            if (FloorPartialRelay != null && FloorPartialRelay(netId, drop, frame, sequenceOperation))
                return;
            transport.BroadcastCombatSync(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private static byte[] PartialCollectFrame(uint sequence, string netId, string itemId, ulong attempt, int taken, int remaining,
            float x, float y, float z)
        {
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion); writer.Write(SubDropPartialCollect); writer.Write(sequence);
                writer.Write(DropPartialCollectPolicy.WireVersion);
                writer.Write(attempt);
                writer.Write(itemId ?? "");
                writer.Write(taken);
                writer.Write(remaining);
                writer.Write(x); writer.Write(y); writer.Write(z);
                writer.Write(netId ?? "");
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static bool IsPartialClaim(PendingDropClaim claim) => claim.Count > 0 && claim.Count < claim.Value;

        // The host's own partial award reserves the current drop before the personal inventory write. A positive measured
        // count reduces the same source immediately; receipt or report retries never repeat the inventory insertion.
        private bool ApplyAcceptedPartialDropAward(PendingDropClaim claim)
        {
            if (!CanAwardClaim(claim)) return false;
            string netId = CanonicalDropId(claim.Ids);
            int applied = claim.PartialAppliedCount > 0 ? claim.PartialAppliedCount : claim.Count;
            int remaining = claim.Value - applied;
            ulong winner = LocalSteamId();
            if (netId == null || !TryReserveAcceptedDropReceipt(claim.Drop, winner)) return false;
            if (claim.PartialPlacementApplied)
                return TryFinishAcceptedPartialDropAward(claim, netId, winner, remaining);
            if (!IsDropPlacementCurrent(claim))
            {
                if (CanRestoreDropPlacement(claim)) TryReleaseAcceptedDropReceipt(claim.Drop, winner);
                return false;
            }
            DropPlacementOutcome placement = TryPlacePartialLocally(claim, out int actual);
            if (placement != DropPlacementOutcome.Placed && actual <= 0)
            {
                // No positive quantity was observed. Never mark it collected after a callback may have replaced this
                // session, and release only while the pinned world lives.
                if (CanRestoreDropPlacement(claim)) TryReleaseAcceptedDropReceipt(claim.Drop, winner);
                return false;
            }
            claim.PartialAppliedCount = placement == DropPlacementOutcome.Placed ? claim.Count : actual;
            applied = claim.PartialAppliedCount;
            remaining = claim.Value - applied;
            if (!IsDropPlacementCurrent(claim)) return false;
            claim.PartialPlacementApplied = true;
            claim.PartialSourceWasWholeCollect = false;
            DropClaimRuntimeState settlementState = dropClaimRuntimeState;
            if (settlementState == null) return true;
            settlementState.PendingPartialSettlements[netId] = claim;
            if (!claim.PartialRemainderApplied)
            {
                if (!IsDropPlacementCurrent(claim)) return true;
                claim.PartialRemainderApplied = true;
                ReducePartialDrop(claim.Drop, applied);
            }
            if (!IsDropPlacementCurrent(claim, remaining)) return true;
            if (!TryFinishAcceptedPartialDropAward(claim, netId, winner, remaining))
                return true;
            return true;
        }

        private bool TryFinishAcceptedPartialDropAward(PendingDropClaim claim, string netId, ulong winner, int remaining)
        {
            int taken = claim.PartialAppliedCount > 0 ? claim.PartialAppliedCount : claim.Count;
            if (remaining != claim.Value - taken) return false;
            bool remainderAlreadyApplied = claim.PartialRemainderApplied;
            if (!IsDropPlacementCurrent(claim, remainderAlreadyApplied ? remaining : claim.Value)) return true;
            if (!TryHostPartialCollect(winner, claim.Attempt, claim.Drop, claim.Ids, claim.ItemId,
                    taken, remaining, remainderAlreadyApplied,
                    () => IsDropPlacementCurrent(claim, remainderAlreadyApplied ? remaining : claim.Value))) return false;
            if (!IsDropPlacementCurrent(claim, remainderAlreadyApplied ? remaining : claim.Value))
            {
                RemovePendingPartialSettlement(claim, netId);
                return true;
            }
            if (!remainderAlreadyApplied)
            {
                claim.PartialRemainderApplied = true;
                ReducePartialDrop(claim.Drop, taken);
            }
            if (!IsDropPlacementCurrent(claim, remaining))
            {
                RemovePendingPartialSettlement(claim, netId);
                return true;
            }
            Vector3 pos = GetDropPosition(claim.Drop);
            if (!IsDropPlacementCurrent(claim, remaining))
            {
                RemovePendingPartialSettlement(claim, netId);
                return true;
            }
            SendDropPartialCollectEvent(netId, claim.ItemId, claim.Attempt, taken, remaining, pos.x, pos.y, pos.z, claim.Drop);
            RemovePendingPartialSettlement(claim, netId);
            return true;
        }

        private void RemovePendingPartialSettlement(PendingDropClaim claim, string netId)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state != null && state.PendingPartialSettlements.TryGetValue(netId, out PendingDropClaim pending) &&
                ReferenceEquals(pending, claim)) state.PendingPartialSettlements.Remove(netId);
        }

        private void RetryPendingPartialSettlements()
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || state.PendingPartialSettlements.Count == 0) return;
            foreach (var pair in new List<KeyValuePair<string, PendingDropClaim>>(state.PendingPartialSettlements))
            {
                PendingDropClaim claim = pair.Value;
                int expected = claim?.PartialRemainderApplied == true
                    ? claim.Value - claim.PartialAppliedCount : claim?.Value ?? 0;
                if (claim == null || !claim.PartialPlacementApplied || !IsDropPlacementCurrent(claim, expected))
                {
                    state.PendingPartialSettlements.Remove(pair.Key);
                    continue;
                }
                TryFinishAcceptedPartialDropAward(claim, pair.Key, LocalSteamId(),
                    claim.Value - (claim.PartialAppliedCount > 0 ? claim.PartialAppliedCount : claim.Count));
            }
        }

        // A member's partial award is measured once. Its exact source remainder and per-attempt settlement are retained
        // while the requested receipt is corrected, then the exact count is sent.
        private bool ApplyMemberPartialAward(PendingDropClaim claim)
        {
            if (!CanAwardClaim(claim)) return false;
            string netId = CanonicalDropId(claim.Ids);
            if (netId == null) return false;
            DropPlacementOutcome placement = TryPlacePartialLocally(claim, out int applied);
            if (placement != DropPlacementOutcome.Placed && applied <= 0) return false;
            int taken = placement == DropPlacementOutcome.Placed ? claim.Count : applied;
            if (taken <= 0 || taken > claim.Count || taken >= claim.Value) return false;
            return ApplyMemberMeasuredPartialAward(claim, netId, taken, wholeCollect: false);
        }

        private bool ApplyMemberMeasuredPartialAward(PendingDropClaim claim, string dropId, int applied, bool wholeCollect)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || claim == null || dropId == null || applied <= 0 || applied >= claim.Value ||
                applied > claim.Count || !IsDropPlacementCurrent(claim)) return false;
            string key = MemberPartialSettlementKey(dropId, claim.Attempt);
            if (key == null) return false;
            claim.PartialAppliedCount = applied;
            claim.PartialPlacementApplied = true;
            claim.PartialSourceWasWholeCollect = wholeCollect;
            state.PendingMemberPartialSettlements[key] = claim;
            if (!claim.PartialRemainderApplied)
            {
                if (!IsDropPlacementCurrent(claim)) return true;
                int remaining = claim.Value - applied;
                if (wholeCollect)
                {
                    if (!TryRestorePartialSourceDrop(claim, applied)) return true;
                }
                else
                {
                    claim.PartialRemainderApplied = true;
                    ReducePartialDrop(claim.Drop, applied);
                }
                claim.PartialRemainderApplied = true;
                if (!IsDropPlacementCurrent(claim, remaining)) return true;
            }
            TryResumeMemberPartialSettlement(claim, dropId);
            return true;
        }

        private bool TryResumeMemberPartialSettlement(PendingDropClaim claim, string dropId)
        {
            int applied = claim?.PartialAppliedCount ?? 0;
            int remaining = (claim?.Value ?? 0) - applied;
            if (claim == null || dropId == null || applied <= 0 || remaining <= 0)
            {
                RetireMemberPartialSettlement(claim, dropId);
                return true;
            }
            if (claim.MemberPartialSettlementRetired) return true;
            if (!IsDropPlacementCurrent(claim, remaining))
            {
                RetireMemberPartialSettlement(claim, dropId);
                return true;
            }
            if (!TryEnsureMemberAwardCount(claim, dropId, applied)) return true;
            if (!IsDropPlacementCurrent(claim, remaining))
            {
                RetireMemberPartialSettlement(claim, dropId);
                return true;
            }
            Vector3 pos = GetDropPosition(claim.Drop);
            if (!IsDropPlacementCurrent(claim, remaining))
            {
                RetireMemberPartialSettlement(claim, dropId);
                return true;
            }
            SendDropPartialCollectEvent(dropId, claim.ItemId, claim.Attempt, applied, remaining,
                pos.x, pos.y, pos.z, claim.Drop);
            RemoveMemberPartialSettlement(claim, dropId);
            return true;
        }

        private bool TryEnsureMemberAwardCount(PendingDropClaim claim, string dropId, int applied)
        {
            Func<string, ulong, bool> remove = memberAwardRemove;
            Func<string, ulong, string, int, bool> write = memberAwardWrite;
            Func<List<MemberAwardReceipt>> list = memberAwardList;
            if (claim == null || dropId == null || applied <= 0 || applied >= claim.Value ||
                remove == null || write == null || list == null) return false;

            if (!TryReadMemberAward(dropId, claim.Attempt, list, out bool found, out MemberAwardReceipt held)) return false;
            if (found) hasUnreconciledHeldAwards = true;
            if (!IsDropPlacementCurrent(claim, claim.Value - applied)) return false;
            if (found && (held.ItemId != claim.ItemId || held.Value != applied && held.Value != claim.Count)) return false;
            if (found && held.Value == applied) return IsDropPlacementCurrent(claim, claim.Value - applied);

            // First try to remove the stale requested-count receipt. The callback may refuse after performing its write,
            // so inspect storage rather than trusting its bool. No new receipt is written after the captured target expires.
            if (found)
            {
                try { remove(dropId, claim.Attempt); }
                catch (Exception) { }
                if (!IsDropPlacementCurrent(claim, claim.Value - applied)) return false;
                if (!TryReadMemberAward(dropId, claim.Attempt, list, out found, out held)) return false;
                if (!IsDropPlacementCurrent(claim, claim.Value - applied)) return false;
                if (found && held.ItemId == claim.ItemId && held.Value == applied)
                    return IsDropPlacementCurrent(claim, claim.Value - applied);
                if (found) return false;
            }

            if (!IsDropPlacementCurrent(claim, claim.Value - applied)) return false;
            // The callback can persist the receipt and still report refusal. Arm reconciliation before crossing it.
            hasUnreconciledHeldAwards = true;
            try { write(dropId, claim.Attempt, claim.ItemId, applied); }
            catch (Exception) { }
            if (!TryReadMemberAward(dropId, claim.Attempt, list, out found, out held)) return false;
            return found && held.ItemId == claim.ItemId && held.Value == applied &&
                IsDropPlacementCurrent(claim, claim.Value - applied);
        }

        private static bool TryReadMemberAward(string dropId, ulong attempt, Func<List<MemberAwardReceipt>> list,
            out bool found, out MemberAwardReceipt receipt)
        {
            found = false;
            receipt = default(MemberAwardReceipt);
            List<MemberAwardReceipt> held;
            try { held = list?.Invoke(); }
            catch (Exception) { return false; }
            if (dropId == null || held == null) return false;
            foreach (MemberAwardReceipt entry in held)
                if (entry.DropId == dropId && entry.Attempt == attempt)
                {
                    if (found) return false;
                    found = true;
                    receipt = entry;
                }
            return true;
        }

        private void RetryPendingMemberPartialSettlements()
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || state.PendingMemberPartialSettlements.Count == 0) return;
            foreach (KeyValuePair<string, PendingDropClaim> pair in
                new List<KeyValuePair<string, PendingDropClaim>>(state.PendingMemberPartialSettlements))
            {
                PendingDropClaim claim = pair.Value;
                if (claim == null || !claim.PartialPlacementApplied ||
                    !IsDropPlacementCurrent(claim, claim.Value - claim.PartialAppliedCount))
                {
                    RetireMemberPartialSettlement(claim, CanonicalDropId(claim?.Ids));
                    continue;
                }
                TryResumeMemberPartialSettlement(claim, CanonicalDropId(claim.Ids));
            }
        }

        // Adds the requested count without reducing the drop. A refusal may
        // follow a partial inventory mutation, so its exact observed count
        // decides the remainder; an unknown effect leaves the source intact.
        private DropPlacementOutcome TryPlacePartialLocally(PendingDropClaim claim, out int applied)
        {
            applied = 0;
            if (claim?.Drop?.res == null || claim.PlayerData == null || claim.Count <= 0 || claim.Count >= claim.Value ||
                !IsDropPlacementCurrent(claim) || claim.PlayerData.CanAddCount(claim.ItemId, true, true) < claim.Count)
                return DropPlacementOutcome.NotPlaced;
            int before;
            try { before = claim.PlayerData.GetItemsCount(claim.ItemId, true); }
            catch (Exception) { return DropPlacementOutcome.Unclear; }
            bool result = false;
            Exception error = null;
            try { result = claim.PlayerData.AddItem(claim.ItemId, claim.Count); }
            catch (Exception ex) { error = ex; }
            int after;
            try { after = claim.PlayerData.GetItemsCount(claim.ItemId, true); }
            catch (Exception) { return DropPlacementOutcome.Unclear; }
            if (!IsDropPlacementCurrent(claim))
            {
                return DropPlacementOutcome.Unclear;
            }
            long delta = (long)after - before;
            if (delta > 0L && delta < claim.Count)
            {
                // The native add refused or threw after a measurable partial
                // insertion. The shared remainder is based on the quantity
                // actually added, never the larger requested count.
                applied = (int)delta;
                return DropPlacementOutcome.Unclear;
            }
            DropPlacementOutcome outcome = DropPlacementPolicy.Decide(true, result, error != null, before, after,
                claim.Count, true);
            if (outcome == DropPlacementOutcome.Placed) applied = claim.Count;
            return outcome;
        }

        // A held partial award whose answer names its count is sent again with the replica's remainder, never applied twice.
        private void ReplayPartialAward(MemberAwardReceipt held, ulong attempt)
        {
            if (!dropsByNetId.TryGetValue(held.DropId, out DropResGameObject drop) || !IsUsableDrop(drop) || drop.res == null) return;
            Vector3 pos = GetDropPosition(drop);
            SendDropPartialCollectEvent(held.DropId, held.ItemId, attempt, held.Value, drop.res.value, pos.x, pos.y, pos.z, drop);
        }

        // d-wgo7b: the host's partial receipt, written before the grant is consumed. The row is per attempt and never enters
        // the collected set, the tombstones or the durable collected ids.
        // The partial row is keyed by its drop and its attempt, so each partial collect has its own row and the drop's
        // reservation row (keyed by the drop alone) is never overwritten by one.
        internal static string PartialRowKey(string canonicalDropId, ulong attempt) =>
            canonicalDropId + "#" + attempt.ToString(CultureInfo.InvariantCulture);

        private static bool PartialReceipt(Func<string, string, uint, ulong, string, int, int, ulong, bool> writer, string rowKey, string dropId, uint ordinal, ulong winner,
            string itemId, int count, int remaining, ulong attempt) =>
            writer != null && writer(rowKey, dropId, ordinal, winner, itemId, count, remaining, attempt);

        private void HandleDropPartialCollect(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !CheckSequence(reader, senderID)) return;
            if (reader.ReadByte() != DropPartialCollectPolicy.WireVersion) return;
            ulong attempt = reader.ReadUInt64();
            string itemId = BoundedBinaryReads.ReadString(reader);
            int taken = reader.ReadInt32();
            int remaining = reader.ReadInt32();
            float x = reader.ReadSingle(), y = reader.ReadSingle(), z = reader.ReadSingle();
            string netId = BoundedBinaryReads.ReadString(reader);
            if (reader.BaseStream.Position != reader.BaseStream.Length) return;
            if (attempt == 0UL || taken <= 0 || remaining < 0 || string.IsNullOrEmpty(itemId) ||
                !DropClaimPolicy.IsFinite(x) || !DropClaimPolicy.IsFinite(y) || !DropClaimPolicy.IsFinite(z) ||
                !DropClaimPolicy.IsSaneClaimId(netId)) return;
            var ids = new List<string> { netId };
            if (!dropsByNetId.TryGetValue(netId, out DropResGameObject drop) || !IsUsableDrop(drop))
            {
                // A floor drop this machine does not hold: the host arbitrates it in its registry (decision 102).
                if (IsHost && FloorRegistryPartialCollect != null)
                    FloorRegistryPartialCollect(senderID.m_SteamID, attempt, ids, itemId, taken, remaining);
                return;
            }
            if (drop.res.id != itemId || !DropPartialCollectPolicy.ReplicaMayReduce(drop.res.value, taken, remaining)) return;
            if (!IsHost)
            {
                // A replica reduces once: a replay or a mismatched value finds the count already moved and changes nothing.
                ReducePartialDrop(drop, taken);
                return;
            }
            // The arbiter: every read-only check and the receipt run before the grant is consumed and the drop reduced once.
            if (!TryHostPartialCollect(senderID.m_SteamID, attempt, drop, ids, itemId, taken, remaining)) return;
            ReducePartialDrop(drop, taken);
        }

        // The host's arbitration of one partial collect of a drop it holds. Read-only checks first; then the receipt (the
        // partial row and the drop's remainder reservation), then the consumed grant. A refused receipt changes nothing.
        private bool TryHostPartialCollect(ulong winner, ulong attempt, DropResGameObject drop, IList<string> ids, string itemId,
            int taken, int remaining, bool sourceAlreadyReduced = false, Func<bool> stillCurrent = null)
        {
            DropClaimTable book = hostDropClaims;
            if (book == null || drop == null || drop.res == null || !IsUsableDrop(drop) || drop.res.id != itemId ||
                (sourceAlreadyReduced ? drop.res.value != remaining :
                    !DropPartialCollectPolicy.ReplicaMayReduce(drop.res.value, taken, remaining))) return false;
            if (!book.TryPartialRemainderOf(winner, attempt, ids, taken, out int grantRemainder) || grantRemainder != remaining)
                return false;
            string dropId = CanonicalDropId(ids);
            if (dropId == null || !TryGetDropRankOrdinal(drop, out ulong ordinal) || ordinal > uint.MaxValue) return false;
            string rowKey = PartialRowKey(dropId, attempt);
            if (!PartialReceipt(dropPartialReceiptCheck, rowKey, dropId, (uint)ordinal, winner, itemId, taken, remaining, attempt))
                return false;
            if (stillCurrent != null && !stillCurrent()) return false;
            if (!PartialReceipt(dropPartialReceipt, rowKey, dropId, (uint)ordinal, winner, itemId, taken, remaining, attempt))
                return false;
            if (stillCurrent != null && !stillCurrent()) return false;
            return book.ConsumePartialGrant(winner, attempt, ids, taken);
        }

        /// <summary>
        /// d-wgo7c (decision 102, note EC fix 2). Restart: each restored drop's partial rows apply in attempt order (see
        /// DropPartialRestorePolicy.Plan), and the claim book then holds the drop's value as its remainder. A drop that was not
        /// restored has its rows pruned. A row matching neither value leaves its drop as it is and is logged.
        /// </summary>
        internal bool TryRestorePartialDrops(IReadOnlyList<DropPartialRow> rows)
        {
            DropClaimTable book = hostDropClaims;
            if (rows == null || book == null || !IsHost) return false;
            List<DropPartialRestoreStep> steps = DropPartialRestorePolicy.Plan(new List<DropPartialRow>(rows),
                id => dropsByNetId.TryGetValue(id, out DropResGameObject found) && IsUsableDrop(found) && found.res != null
                    ? found.res.value : -1);
            bool all = true;
            foreach (DropPartialRestoreStep step in steps)
            {
                if (!step.Restored)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Pruned the partial rows of '{step.DropId}': the drop was not restored.");
                    continue;
                }
                DropResGameObject drop = dropsByNetId[step.DropId];
                if (step.Reduce) ReducePartialDrop(drop, drop.res.value - step.NewValue);
                if (step.Unmatched)
                    CoopMod.Logger.LogWarning($"{LogPrefix} Left the drop '{step.DropId}' as it is: a partial row matched neither its saved value nor its remainder.");
                all &= book.RestorePartialRemaining(new List<string> { step.DropId }, drop.res.value);
            }
            return all;
        }

        private static void ReducePartialDrop(DropResGameObject drop, int taken)
        {
            drop.res.value -= taken;
            drop.RedrawStackCounter();
        }

        private void HandleDropOutcomeQuery(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsHost || !CheckSequence(reader, senderID)) return;
            if (reader.ReadByte() != DropOutcomePolicy.WireVersion) return;
            ulong attempt = reader.ReadUInt64();
            // A bind offer request: attempt zero and no ids. The host offers the sender its open reservations.
            if (attempt == 0UL)
            {
                if (reader.BaseStream.Position == reader.BaseStream.Length) SendBindOffers(senderID);
                return;
            }
            if (!DropClaimPolicy.TryReadClaimIds(reader, out var ids) ||
                reader.BaseStream.Position != reader.BaseStream.Length) return;
            DropOutcomeAnswer answer = DecideOutcomeAnswerFor(senderID.m_SteamID, attempt, ids, out int grantedCount);
            // A winner that rejoins is answered and then collects: its membership token is minted here, so the collect it
            // sends next is judged against a current lifetime.
            if (answer == DropOutcomeAnswer.AwardedToYou) GetDropClaimRequesterLifetime(senderID.m_SteamID);
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            byte[] frame = OutcomeFrame(SubDropOutcomeAnswer, attempt, ids, w => { w.Write((byte)answer); w.Write(grantedCount); }, sequenceOperation);
            if (frame != null) SteamP2PManager.Instance?.SendCombatSyncToPeer(senderID, frame,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private void HandleDropOutcomeAnswer(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || IsHost ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(senderID) || !CheckSequence(reader, senderID)) return;
            if (reader.ReadByte() != DropOutcomePolicy.WireVersion) return;
            ulong attempt = reader.ReadUInt64();
            if (!DropClaimPolicy.TryReadClaimIds(reader, out var ids)) return;
            byte code = reader.ReadByte();
            int grantedCount = reader.ReadInt32();
            if (code > (byte)DropOutcomeAnswer.CollectedByYou || grantedCount < 0 ||
                reader.BaseStream.Position != reader.BaseStream.Length) return;
            // Attempt zero is an unsolicited offer of an open reservation at this session's bind (orchestrator note DO).
            if (attempt == 0UL)
            {
                if (code == (byte)DropOutcomeAnswer.AwardedToYou) OfferAward(ids);
                return;
            }
            ResolveOutcomeAnswer(attempt, ids, (DropOutcomeAnswer)code, grantedCount);
        }

        // The member takes an offered award only in its current session, for a drop id, from the lobby owner. It applies the
        // award once: a held receipt is sent again instead, and a drop object it does not hold is declined so the host
        // releases the reservation.
        private void OfferAward(IList<string> ids)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (ids.Count != 1 || transport == null || !transport.TryGetStateReceiverSession(out var current) || current == null ||
                !ReferenceEquals(current, outcomeBindSession)) return;
            string dropId = ids[0];
            if (!DropClaimPolicy.IsSaneClaimId(dropId)) return;
            if (TryFindMemberPartialSettlementForDrop(dropId, out PendingDropClaim settling))
            {
                if (IsDropPlacementCurrent(settling, settling.Value - settling.PartialAppliedCount))
                    TryResumeMemberPartialSettlement(settling, dropId);
                return;
            }
            PendingDropClaim pending = FindPendingDropClaim(ids);
            if (pending != null)
            {
                if (pending.Carry) return;
                // A live attempt already gives this offer a nonzero operation token and the full admission snapshot. Let
                // its normal grant/outcome path settle instead of replacing it with an attempt-zero synthetic claim.
                if (CanAwardClaim(pending)) return;
                RemovePendingDropClaim(pending);
            }
            if (TryFindMemberAwardForDrop(dropId, out MemberAwardReceipt held))
            {
                // d-wgo7c (note EC fix 3): an applied partial award leaves its remainder on this machine. Its offer is skipped; a
                // whole award's drop is collected, so only that one is sent again.
                if (dropsByNetId.TryGetValue(dropId, out DropResGameObject appliedDrop) && IsUsableDrop(appliedDrop)) return;
                SendDropCollectEvent(held.DropId, held.ItemId, held.Value, 0f, 0f, 0f);
                return;
            }
            if (!dropsByNetId.TryGetValue(dropId, out DropResGameObject drop) || !IsUsableDrop(drop))
            {
                SendOpenReservationDecline(dropId);
                return;
            }
            WorldGameObject player = MainGame.me?.player;
            if (player == null)
            {
                SendOpenReservationDecline(dropId);
                return;
            }
            List<string> claimIds = CollectKnownClaimIds(drop);
            if (claimIds.Count == 0)
            {
                SendOpenReservationDecline(dropId);
                return;
            }
            // The offer itself is not a grant attempt and carries no requested count. Ask through the ordinary claim path
            // first, so any native insertion and measured partial report are tied to a current authenticated attempt.
            TryLocalDropClaim(drop, player, drop.res.value, int.MaxValue);
            if (FindPendingDropClaim(claimIds) == null)
                SendOpenReservationDecline(dropId);
        }

        private bool TryFindMemberAwardForDrop(string dropId, out MemberAwardReceipt receipt)
        {
            receipt = default(MemberAwardReceipt);
            if (TryFindMemberPartialSettlementForDrop(dropId, out PendingDropClaim settlement))
            {
                receipt = new MemberAwardReceipt(dropId, settlement.Attempt, settlement.ItemId, settlement.PartialAppliedCount);
                return true;
            }
            List<MemberAwardReceipt> held;
            try { held = memberAwardList?.Invoke(); }
            catch (Exception) { return false; }
            if (dropId == null || held == null) return false;
            if (ContainsAttemptedAward(held)) hasUnreconciledHeldAwards = true;
            foreach (MemberAwardReceipt entry in held)
                if (entry.DropId == dropId)
                {
                    receipt = entry;
                    return true;
                }
            return false;
        }

        // A member's decline of its open reservation (attempt zero): the decline names the drop only, and the host decides it.
        private void SendOpenReservationDecline(string dropId)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null) return;
            byte[] frame = ClaimFrame(SubDropClaimDecline, 0UL, new List<string> { dropId }, null, sequenceOperation);
            if (frame != null) transport.SendCombatSyncToHost(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        // The host's decline of an open reservation. Only the recorded winner, while it is a lobby member, and only while the
        // row is still Reserved: the Released row is written before the grant is forgotten. Any other sender changes nothing.
        private void HandleOpenReservationDecline(CSteamID sender, IList<string> ids)
        {
            string dropId = CanonicalDropId(ids);
            Func<string, DropRowFacts> rows = dropRowFacts;
            Func<string, ulong, bool> release = dropReleaseReceipt;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (dropId == null || rows == null || release == null || transport == null || !transport.IsCurrentLobbyMember(sender)) return;
            DropRowFacts row = rows(dropId);
            if (!row.Judged || row.State != DropOutcomePolicy.RowReserved || row.Winner != sender.m_SteamID) return;
            if (!release(dropId, sender.m_SteamID)) return;
            hostDropClaims?.CancelGrantOfRequester(sender.m_SteamID, ids);
        }

        // The host offers each open, non-carry reservation of this member at its session bind: an unsolicited AwardedToYou
        // with attempt zero for the drop. The rows are read from the durable ledger, so restored ones are offered too.
        private void SendBindOffers(CSteamID member)
        {
            Func<List<DropReservationRow>> open = dropOpenReservations;
            List<DropReservationRow> rows = open?.Invoke();
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (rows == null || transport == null ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null) return;
            foreach (DropReservationRow row in rows)
            {
                if (row.Winner != member.m_SteamID || IsCarryClassItem(row.ItemId)) continue;
                if (!transport.IsCurrentLobbyMember(member) ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) ||
                    !ReferenceEquals(current, session)) return;
                object sequenceOperation = CaptureSyncSequenceOperation();
                if (sequenceOperation == null) return;
                byte[] frame = OutcomeFrame(SubDropOutcomeAnswer, 0UL, new List<string> { row.DropId },
                    w => { w.Write((byte)DropOutcomeAnswer.AwardedToYou); w.Write(0); }, sequenceOperation);
                if (frame != null && transport.SendCombatSyncToPeer(member, frame, () =>
                    IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    transport.TryGetStateReceiverSession(out ActorOperationSessionBinding live) &&
                    ReferenceEquals(live, session) && transport.IsCurrentLobbyMember(member) &&
                    transport.TryGetStateReceiverSession(out ActorOperationSessionBinding afterMembership) &&
                    ReferenceEquals(afterMembership, session) && IsSyncSequenceOperationCurrent(sequenceOperation)) &&
                    transport.TryGetStateReceiverSession(out ActorOperationSessionBinding afterSend) &&
                    ReferenceEquals(afterSend, session) && transport.IsCurrentLobbyMember(member) &&
                    transport.TryGetStateReceiverSession(out ActorOperationSessionBinding finalSession) &&
                    ReferenceEquals(finalSession, session))
                    hostDropClaims?.MarkOpenReservationOffered(member.m_SteamID, row.DropId, session);
            }
        }

        // The member's bind offer request: attempt zero and no ids.
        private void SendBindOfferRequest(SteamP2PManager transport)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null) return;
            byte[] frame = OutcomeFrame(SubDropOutcomeQuery, 0UL, null, null, sequenceOperation);
            if (frame != null) transport.SendCombatSyncToHost(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        // The member acts on the host's answer for one of its claims. Only an award to this member that it has not applied
        // is applied; a held receipt is sent again and never applied twice; Unknown changes nothing, so a claim is never
        // guessed. A Collected answer clears the receipt.
        private void ResolveOutcomeAnswer(ulong attempt, IList<string> ids, DropOutcomeAnswer answer, int grantedCount)
        {
            string dropId = CanonicalDropId(ids);
            if (dropId == null) return;
            if (TryFindMemberPartialSettlement(dropId, attempt, out PendingDropClaim settlement))
            {
                TryResumeMemberPartialSettlement(settlement, dropId);
                return;
            }
            PendingDropClaim claim = FindPendingDropClaim(ids);
            if (claim != null && (claim.Carry || claim.Attempt != attempt)) claim = null;
            // d-wgo7b: an award for a count this claim did not ask for is not applied (the answer is never guessed).
            if (answer == DropOutcomeAnswer.AwardedToYou && grantedCount > 0 && claim != null && claim.Count != grantedCount) return;
            if (answer == DropOutcomeAnswer.CollectedByYou)
            {
                if (claim != null) RemovePendingDropClaim(claim);
                memberAwardRemove?.Invoke(dropId, attempt);
                return;
            }
            if (answer == DropOutcomeAnswer.Unknown) return;
            if (answer == DropOutcomeAnswer.AwardedToYou && (grantedCount == 0 || claim == null || claim.Count == grantedCount) &&
                TryFindMemberAward(dropId, attempt, out MemberAwardReceipt held) &&
                (grantedCount == 0 || held.Value == grantedCount ||
                 claim == null && held.Value > 0 && held.Value < grantedCount))
            {
                if (claim != null) RemovePendingDropClaim(claim);
                // A held partial award is replayed at its count while its drop is still held here: a whole award's drop is collected.
                if (grantedCount > 0 && dropsByNetId.TryGetValue(held.DropId, out DropResGameObject heldDrop) && IsUsableDrop(heldDrop))
                    ReplayPartialAward(held, attempt);
                else if (grantedCount > held.Value)
                    return; // A measured underfill is a partial receipt; never promote it to a whole DropCollect.
                else SendDropCollectEvent(held.DropId, held.ItemId, held.Value, 0f, 0f, 0f);
                return;
            }
            if (answer == DropOutcomeAnswer.AwardedToYou && claim != null && IsPartialClaim(claim) &&
                !DropPartialAwardRule.MayApply(claim.Count, claim.Value, grantedCount)) return;
            if (claim == null) return;
            switch (answer)
            {
                case DropOutcomeAnswer.AwardedToYou:
                    RemovePendingDropClaim(claim);
                    if (!TryApplyMemberAward(claim)) SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);
                    return;
                case DropOutcomeAnswer.AwardedToOther:
                    RemovePendingDropClaim(claim);
                    RememberDropClaimDenial(claim.Ids, Time.realtimeSinceStartup);
                    return;
                case DropOutcomeAnswer.NotAwarded:
                    // Nothing is reserved and nothing collected: the claim is dropped without applying anything.
                    RemovePendingDropClaim(claim);
                    return;
            }
        }

        // A member asks about every applied award it still holds, once per session bind: the host answers from its records,
        // and a held award to this member is collected again so the host settles it.
        private void RequeryHeldAwards(float now)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null)
                return;

            object bindingIdentity = GetMemberAwardBindingIdentity(session);
            bool bindingChanged = !ReferenceEquals(session, outcomeBindSession) ||
                !ReferenceEquals(bindingIdentity, outcomeBindAwardIdentity);
            if (bindingChanged)
            {
                outcomeBindSession = session;
                outcomeBindAwardIdentity = bindingIdentity;
                heldAwardSettler.Reset();
                hasUnreconciledHeldAwards = false;
                memberAwardBindRecoveryPending = memberAwardList != null;
                memberAwardForeignSessionsForgotten = memberAwardForgetOtherSessions == null;
                memberAwardBindOfferSent = false;
                nextMemberAwardBindRecoveryAt = now;
                // The initial list read is the validated read for this binding; do not poll again in the same frame.
                nextHeldAwardCheckAt = now + 1f;
            }

            if (!memberAwardBindOfferSent)
            {
                if (OutcomeQueriesEnabled) SendBindOfferRequest(transport);
                memberAwardBindOfferSent = true;
            }
            if (!memberAwardBindRecoveryPending || now < nextMemberAwardBindRecoveryAt) return;

            // Failed cleanup or an unavailable list stays pending and retries no faster than once per second. Do not read
            // receipts until other-session cleanup is confirmed, and remember successful cleanup across list retries.
            nextMemberAwardBindRecoveryAt = now + 1f;
            if (!memberAwardForeignSessionsForgotten)
            {
                bool forgotten;
                try { forgotten = memberAwardForgetOtherSessions(); }
                catch (Exception) { forgotten = false; }
                if (!forgotten) return;
                memberAwardForeignSessionsForgotten = true;
            }

            Func<List<MemberAwardReceipt>> list = memberAwardList;
            if (list == null)
            {
                memberAwardBindRecoveryPending = false;
                return;
            }
            List<MemberAwardReceipt> held;
            try { held = list(); }
            catch (Exception) { return; }
            if (held == null) return;

            memberAwardBindRecoveryPending = false;
            hasUnreconciledHeldAwards = ContainsAttemptedAward(held);
            nextHeldAwardCheckAt = now + 1f;
            foreach (MemberAwardReceipt entry in held)
            {
                // An offered award (attempt zero) is settled by the bind offer, not by a request for one attempt.
                if (entry.Attempt == 0UL) continue;
                SendDropOutcomeQuery(transport, entry.Attempt, new List<string> { entry.DropId });
            }
        }

        // P2A-S30. A whole pickup the host settles normally leaves its receipt on the member: the host sends no
        // acknowledgement, and the answer that retires a receipt (CollectedByYou) came only at a session bind. Receipts then
        // piled up until the list was full and every later grant was declined. While the session runs, the member asks again
        // about each held award it applied here, first five seconds after it saw the receipt and then every fifteen seconds,
        // at most six times: the answer is the same one the bind requery gets (CollectedByYou retires the receipt, a grant
        // the host still holds sends the collect again). An offered award (attempt zero) is settled by the bind offer, and
        // a partial award whose drop is still held here keeps its remainder on this machine, so neither is asked about.
        private void SettleHeldAwards(float now)
        {
            if (!OutcomeQueriesEnabled || memberAwardBindRecoveryPending || !hasUnreconciledHeldAwards ||
                now < nextHeldAwardCheckAt) return;
            nextHeldAwardCheckAt = now + 1f;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session) || session == null ||
                !ReferenceEquals(session, outcomeBindSession) ||
                !ReferenceEquals(GetMemberAwardBindingIdentity(session), outcomeBindAwardIdentity)) return;
            List<MemberAwardReceipt> held;
            try { held = memberAwardList?.Invoke(); }
            catch (Exception) { return; }
            if (held == null) return;
            hasUnreconciledHeldAwards = ContainsAttemptedAward(held);
            if (!hasUnreconciledHeldAwards)
            {
                heldAwardSettler.Reset();
                return;
            }
            foreach (MemberAwardReceipt entry in heldAwardSettler.Due(now, held, HoldsAwardRemainderHere))
                SendDropOutcomeQuery(transport, entry.Attempt, new List<string> { entry.DropId });
        }

        private static object GetMemberAwardBindingIdentity(ActorOperationSessionBinding session)
        {
            Func<ActorOperationSessionBinding, object> identity = memberAwardBindingIdentity;
            if (identity == null) return unknownMemberAwardBindingIdentity;
            try { return identity(session) ?? unknownMemberAwardBindingIdentity; }
            catch (Exception) { return unknownMemberAwardBindingIdentity; }
        }

        private static bool ContainsAttemptedAward(IList<MemberAwardReceipt> held)
        {
            for (int i = 0; held != null && i < held.Count; i++)
                if (held[i].Attempt != 0UL && held[i].DropId != null) return true;
            return false;
        }

        private bool HoldsAwardRemainderHere(string dropId) =>
            dropId != null && dropsByNetId != null && dropsByNetId.TryGetValue(dropId, out DropResGameObject drop) &&
            IsUsableDrop(drop);

        // Phase D decision 76: an overhead carry press on an online member asks the host first. The glue holds the
        // press for every action except Native, so the native carry never runs ahead of the host's grant.
        internal CarryPressAction BeginCarryPress(WorldGameObject player, DropResGameObject drop, bool carryClassItem,
            bool localCoopSession)
        {
            if (!IsSyncEnabled) return CarryPressAction.Native;
            bool claimable = drop != null && drop.res != null && !drop.is_collected && !drop.res.is_tech_point;
            CarryPressAction action = CarryHoldPolicy.Decide(IsOnline, IsHost, localCoopSession, carryClassItem,
                claimable, IsMemberCarryClaimOpen(drop));
            if (action == CarryPressAction.HoldAndAsk) TryBeginCarryClaim(player, drop);
            return action;
        }

        // Phase D decision 76, the host side: a member's carry claim for this drop is queued in the round, pending on the
        // host's own book, or granted. Read-only: it mints no id. Fails closed (open) when the runtime state is absent.
        internal bool IsMemberCarryClaimOpen(DropResGameObject drop)
        {
            if (!IsHost || drop == null) return false;
            if (dropClaimRuntimeState == null || dropsByNetId == null) return true;
            var ids = new List<string>();
            foreach (var pair in dropsByNetId)
                if (ReferenceEquals(pair.Value, drop) && DropClaimPolicy.IsSaneClaimId(pair.Key) && !ids.Contains(pair.Key))
                    ids.Add(pair.Key);
            if (ids.Count == 0) return false;
            return hostDropClaims.HasLiveClaim(ids) || hostDropClaimRound.HasCandidateFor(ids) ||
                FindPendingDropClaim(ids) != null;
        }

        // The member's carry claim goes through the same request lane as a ground pickup. It is refused while another
        // claim holds these ids, while a carry is open, and when the lane is unavailable. Carrying needs no inventory
        // room, so only the state checks apply. The native carry waits for the host's grant.
        private void TryBeginCarryClaim(WorldGameObject player, DropResGameObject drop)
        {
            CarryPickupHold hold = carryHold;
            if (IsHost || !IsOnline || hold == null || hold.IsActive || !EnsureDropIdentityLifetimeCurrent()) return;
            if (!IsUsableDrop(drop) || !IsCurrentDropCollector(player)) return;
            List<string> ids = CollectKnownClaimIds(drop);
            if (ids.Count == 0 || AnyKnownDropRemoved(ids)) return;
            if (FindPendingDropClaim(ids) != null || IsDropClaimRecentlyDenied(ids)) return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session)) return;
            if (nextDropClaimAttempt == ulong.MaxValue) return;
            ulong attemptId = nextDropClaimAttempt + 1;
            var claim = new PendingDropClaim
            {
                Carry = true, Drop = drop, Player = player, Game = MainGame.me, Save = MainGame.me?.save,
                Transport = transport,
                Item = drop.res, ItemId = drop.res.id, Value = drop.res.value,
                PlayerData = player.data, Session = session,
                Lifetime = dropIdentityLifetime, Attempt = attemptId, RequestedAt = Time.realtimeSinceStartup
            };
            claim.Ids.AddRange(ids);
            if (!CanStartCarryClaim(claim) || !hold.TryStart(attemptId, ids[0], claim.RequestedAt)) return;
            nextDropClaimAttempt = attemptId;
            // Save-loaded drops publish their local ID before the request, as a ground pickup does.
            if (ids[0].StartsWith(LocalSteamId().ToString(CultureInfo.InvariantCulture) + ":", StringComparison.Ordinal))
                NotifyLocalDropCreated(drop);
            if (!CanStartCarryClaim(claim))
            {
                hold.Abandon();
                return;
            }
            for (int i = 0; i < ids.Count; i++) pendingDropClaims[ids[i]] = claim;
            SendDropClaimRequest(transport, claim);
        }

        private bool CanStartCarryClaim(PendingDropClaim claim)
        {
            if (SteamP2PManager.Instance?.TryGetStateReceiverSession(out var current) != true ||
                !ReferenceEquals(current, claim.Session) || !IsClaimStateCurrent(claim)) return false;
            return true;
        }

        private bool ApplyAcceptedCarry(PendingDropClaim claim)
        {
            Func<DropResGameObject, WorldGameObject, bool> run = CarryAwardRunner;
            return run != null && CanStartCarryClaim(claim) && run(claim.Drop, claim.Player);
        }

        // A carry claim's host answer. Only the hold's state decides: a refusal changes nothing; a grant runs the
        // native carry once; a grant the member does not apply, or no longer wants, is declined so the host frees it.
        private void HandleCarryClaimResult(PendingDropClaim claim, byte flag)
        {
            CarryPickupHold hold = carryHold;
            if (hold == null)
            {
                if (flag == 1) SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);
                return;
            }
            if (flag != 1)
            {
                hold.Refuse(claim.Attempt);
                RememberDropClaimDenial(claim.Ids, Time.realtimeSinceStartup);
                return;
            }
            switch (hold.Grant(claim.Attempt, claim.Ids[0]))
            {
                case CarryGrantVerdict.Apply:
                    if (ApplyAcceptedCarry(claim)) hold.Carried(claim.Attempt);
                    else
                    {
                        hold.ApplyFailed(claim.Attempt);
                        SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);
                    }
                    return;
                case CarryGrantVerdict.Release:
                    SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);
                    return;
                default:
                    return;
            }
        }

        // The hold gave up on its attempt. Withdraw the claim, so a grant that still arrives is answered with a decline.
        private void ExpireCarryClaim(CarryPickupHold carry)
        {
            if (!pendingDropClaims.TryGetValue(carry.DropKey, out PendingDropClaim claim) ||
                !claim.Carry || claim.Attempt != carry.Attempt) return;
            RemovePendingDropClaim(claim);
            SendDropClaimCancel(claim);
        }

        private List<string> CollectKnownClaimIds(DropResGameObject drop)
        {
            var ids = new List<string>(DropClaimPolicy.MaxIdsPerRequest);
            string primary = EnsureDropNetId(drop);
            if (DropClaimPolicy.IsSaneClaimId(primary)) ids.Add(primary);
            foreach (var pair in dropsByNetId)
            {
                if (ids.Count >= DropClaimPolicy.MaxIdsPerRequest) break;
                if (ReferenceEquals(pair.Value, drop) && DropClaimPolicy.IsSaneClaimId(pair.Key) && !ids.Contains(pair.Key))
                    ids.Add(pair.Key);
            }
            return ids;
        }

        private static ulong LocalSteamId() => SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;

        private bool AnyKnownDropRemoved(IList<string> ids)
        {
            for (int i = 0; i < ids.Count; i++)
                if (removedDropNetIds.Contains(ids[i])) return true;
            return false;
        }

        private PendingDropClaim FindPendingDropClaim(IList<string> ids)
        {
            for (int i = 0; i < ids.Count; i++)
                if (pendingDropClaims.TryGetValue(ids[i], out var claim)) return claim;
            return null;
        }

        private void RemovePendingDropClaim(PendingDropClaim claim) =>
            RemovePendingDropClaim(pendingDropClaims, claim);

        private static void RemovePendingDropClaim(Dictionary<string, PendingDropClaim> pending, PendingDropClaim claim)
        {
            for (int i = 0; i < claim.Ids.Count; i++)
                if (pending.TryGetValue(claim.Ids[i], out var stored) && ReferenceEquals(stored, claim))
                    pending.Remove(claim.Ids[i]);
        }

        private void RememberDropClaimDenial(IList<string> ids, float now)
        {
            for (int i = 0; i < ids.Count; i++) recentDropClaimDenials[ids[i]] = now;
        }

        private bool IsDropClaimRecentlyDenied(IList<string> ids)
        {
            for (int i = 0; i < ids.Count; i++)
                if (recentDropClaimDenials.TryGetValue(ids[i], out float at) &&
                    !DropClaimPolicy.IsExpired(Time.realtimeSinceStartup, at, DropClaimDenialRememberSeconds))
                    return true;
            return false;
        }

        private void PurgeDropClaimStateForIds(IList<string> ids)
        {
            if (ids == null || ids.Count == 0) return;
            if (IsHost) hostDropClaims.CancelAndTombstone(ids, Time.realtimeSinceStartup);
            for (int i = 0; i < ids.Count; i++)
                if (pendingDropClaims.TryGetValue(ids[i], out var claim)) RemovePendingDropClaim(claim);
        }

        private bool TryQueueHostDropClaim(ulong requester, ulong attempt, IList<string> replyIds,
            IList<string> canonicalIds, DropResGameObject drop, string itemId, int value,
            float x, float y, float z, ActorOperationSessionBinding session, PendingDropClaim local,
            object requesterLifetime, int count = 0, int capacity = int.MaxValue)
        {
            DropClaimRound round = hostDropClaimRound;
            object sequenceOperation = CaptureSyncSequenceOperation();
            // Decision AX: the rank key is the host's ordinal for this drop. A drop the host has no ordinal for is
            // not ranked, so it is refused rather than ranked on any id a producer chose.
            if (round == null || session == null || sequenceOperation == null || drop == null ||
                !TryGetDropRankOrdinal(drop, out ulong dropOrdinal)) return false;
            return round.TryAdd(requester, attempt, canonicalIds, itemId, value, x, y, z, dropOrdinal,
                new DropClaimRoundEntry
                {
                    Requester = requester, Attempt = attempt, ReplyIds = replyIds,
                    CanonicalIds = canonicalIds, Drop = drop, ItemId = itemId, Value = value,
                    Count = count, Capacity = capacity,
                    Session = session, Lifetime = dropIdentityLifetime,
                    SequenceOperation = sequenceOperation, RequesterLifetime = requesterLifetime,
                    Local = local
                }, count, capacity);
        }

        // The host's rank ordinal for a bound drop (decision AX). Only the host binds drops for claims; a
        // member's round is never built, so this is read on the host alone.
        private bool TryGetDropRankOrdinal(DropResGameObject drop, out ulong ordinal)
        {
            ordinal = 0UL;
            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            return lifetime != null && drop != null &&
                lifetime.TryGetRankOrdinal(drop.GetInstanceID(), drop, out ordinal);
        }

        private object GetDropClaimRequesterLifetime(ulong requester)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (requester == 0UL || state == null) return null;
            if (!state.RequesterLifetimes.TryGetValue(requester, out object lifetime))
            {
                lifetime = new object();
                state.RequesterLifetimes.Add(requester, lifetime);
            }
            return lifetime;
        }

        private bool IsDropClaimRequesterLifetimeCurrent(ulong requester, object lifetime)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            return requester != 0UL && lifetime != null && state != null &&
                state.RequesterLifetimes.TryGetValue(requester, out object current) &&
                ReferenceEquals(current, lifetime);
        }

        // Called only from the receiver's explicit peer-release hook. Phase D d-drop3 (owner decision 100): a departed
        // winner keeps its reservation. The drop stays unclaimable by others until the winner collects, or rejoins and its
        // applied-award receipt settles it. Only its queued, not yet granted, requests are withdrawn.
        private void ForgetDropClaimRequester(ulong requester)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (requester == 0UL || state == null) return;
            state.RequesterLifetimes.Remove(requester);
            state.HostRound.WithdrawRequester(requester);
            // Phase A SAVECUT: a departed requester's held requests go with it; none is answered.
            state.HeldPickups.ForgetSender(requester);
            // A traded item reserved to this member is nobody's reserve once it has left: the drop is an ordinary pickup,
            // so it is never stuck in the world. (A grant the member already holds stays reserved, decision 100.)
            int released = state.HostClaims.ReleaseReservationsOfDepartedMember(requester);
            if (released > 0)
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} {released} traded item(s) reserved to {requester} are open to everyone: it left the session.");
        }

        // Resolve an actual host object, never a same-item neighbour. Used
        // when a request arrives and again when its round is decided.
        // A traded item that did not fit its receiver's inventory is dropped at the receiver's feet and is the receiver's
        // alone (owner decision, P2B-S2 review). The host knows which trade is delivering what to whom, and the receiver
        // never tells it more than the ordinary drop create, so the host decides on its own knowledge: the host's trade
        // manager says whether the drop that member just created is one of the items a committed trade is still
        // delivering to that member (item and count; the replacement a dark-curse organ becomes counts as the item). It
        // is bound by the trade manager and, with nothing bound, no drop is ever reserved this way.
        private static Func<ulong, string, int, bool> tradeOverflowMatcher;

        internal static void BindTradeOverflowMatcher(Func<ulong, string, int, bool> matcher) =>
            tradeOverflowMatcher = matcher;

        private int tradeOverflowReservations;

        // How many drops this host has reserved to a trade's receiver in this lifetime (diagnostics and tests).
        internal int TradeOverflowReservationCount => tradeOverflowReservations;

        // Host only. Called for each new world drop a member created and this host registered (HandleDropCreate), and for
        // each world drop the host created itself (NotifyLocalDropCreated), once, before any claim on it can be decided.
        partial void OnWorldDropRegistered(ulong creator, string netId, string itemId, int value)
        {
            if (!IsHost) return;
            ReserveForTradeReceiver(creator, netId, itemId, value);
        }

        private void ReserveForTradeReceiver(ulong creator, string netId, string itemId, int value)
        {
            DropClaimTable book = hostDropClaims;
            Func<ulong, string, int, bool> matcher = tradeOverflowMatcher;
            if (book == null || matcher == null || creator == 0UL || string.IsNullOrEmpty(itemId) ||
                !DropClaimPolicy.IsSaneClaimId(netId))
                return;
            bool expected;
            try
            {
                expected = matcher(creator, itemId, value);
            }
            catch (Exception)
            {
                // The drop stays an ordinary one: a failed lookup never reserves.
                return;
            }
            if (!expected) return;
            // Ends with the drop, or when the receiver leaves the session (ForgetDropClaimRequester).
            if (!book.ReserveDrop(netId, creator, releaseWhenMemberLeaves: true))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} A traded item dropped for {creator} could not be reserved to it (net_id='{netId}'); it stays open to everyone.");
                return;
            }
            tradeOverflowReservations++;
            CoopMod.Logger.LogDebug(
                $"{LogPrefix} Reserved a traded item that did not fit to its receiver {creator} (net_id='{netId}', item='{itemId}', value={value}).");
        }

        /// <summary>
        /// Host only. True when this host's claim book reserves the drop, under any id this machine knows it by, to a
        /// member other than the host. The host's own collector must then leave the drop alone: asking for a grant is
        /// refused, but the game's collector keeps the drop targeted and it follows the host, and the host's copy is the
        /// one the buyer's reach check and the save use (see <see cref="DropCollectionPrefixPolicy.CollectableCount"/>).
        /// It mints no id and changes nothing, and it costs nothing while no drop is reserved.
        /// </summary>
        internal bool IsDropReservedToAnotherMemberForLocalCollector(DropResGameObject drop)
        {
            if (!IsHost || !IsSyncEnabled || !IsOnline || drop == null) return false;
            DropClaimTable book = hostDropClaims;
            if (book == null || book.ReservationCount == 0) return false;
            ulong local = LocalSteamId();
            foreach (KeyValuePair<string, DropResGameObject> pair in dropsByNetId)
            {
                if (ReferenceEquals(pair.Value, drop) && book.TryGetReservation(pair.Key, out ulong reservedTo) &&
                    !FloorDropReservedGate.MayTake(reservedTo, local))
                    return true;
            }
            return false;
        }

        // Decision 104: the host's own reservation record names the member a floor drop is reserved to. True when it names
        // another member, so the requester may not take the drop, carry included.
        private bool IsDropReservedToOtherMember(string netId, CSteamID requester)
        {
            DropClaimTable book = hostDropClaims;
            return book != null && book.TryGetReservation(netId, out ulong reservedTo) &&
                !FloorDropReservedGate.MayTake(reservedTo, requester.m_SteamID);
        }

        private bool TryResolveClaimedHostDrop(IList<string> ids, string itemId, int value,
            out DropResGameObject drop)
        {
            drop = null;
            if (AnyKnownDropRemoved(ids)) return false;
            DropResGameObject resolved = null;
            for (int i = 0; i < ids.Count; i++)
            {
                if (!dropsByNetId.TryGetValue(ids[i], out var found)) continue;
                if (!IsUsableDrop(found) || (resolved != null && !ReferenceEquals(resolved, found))) return false;
                resolved = found;
            }
            if (resolved == null || resolved.res.id != itemId || resolved.res.value != value ||
                resolved.res.is_tech_point) return false;
            drop = resolved;
            return true;
        }

        // Decision W-D4 (inventory 1 8575 row 2): the host's reach test for a drop claim. It measures the claimant's
        // avatar as the host sees it against the host's drop; the request's own position is never read. It fails
        // closed: a member, a missing drop or an avatar the host cannot place is out of reach. A refusal writes one
        // bounded line and changes no claim, tombstone or round.
        private bool IsClaimantInDropReach(ulong requester, WorldGameObject actor, DropResGameObject drop)
        {
            if (!IsHost || drop == null) return false;
            if (!TryGetClaimantPlane(requester, actor, out float actorX, out float actorY)) return false;
            Vector3 dropPosition = GetDropPosition(drop);
            if (DropClaimPolicy.IsWithinClaimReach(true, actorX, actorY, dropPosition.x, dropPosition.y)) return true;
            LogDropClaimOutOfReach(requester);
            return false;
        }

        // ---- Phase A SAVECUT: the pickup grant under the item hold ---------------------------------
        // While the host's record round holds items, an admitted pickup request is queued, not decided, and the
        // round is not taken. Replay runs the queue through the same round once the hold is off.

        internal void PickupHoldEnabled()
        {
            pickupHoldCycle = new object();
            heldPickupRefusals = 0;
            pickupAskRegistration = SaveCutItemHold.RegisterAskPreparer(PickupAskLane, PreparePickupAsk);
        }

        // Session end: the preparer goes and every held request is dropped with no answer. The requester's own
        // pending claim is rolled back by its own reset.
        internal void PickupHoldDisabled()
        {
            SaveCutItemHold.UnregisterAskPreparer(PickupAskLane, pickupAskRegistration);
            pickupAskRegistration = null;
            pickupHoldCycle = new object();
            heldPickups?.Clear();
        }

        private bool HasHeldPickups()
        {
            SaveCutHeldQueue<HeldPickupRequest> held = heldPickups;
            return held != null && held.HasPending;
        }

        // Admission while the hold is on, or a held request waits: the request is queued and nothing is decided or
        // recorded. A request already waiting for the same attempt is a duplicate and is dropped silently, as the round
        // drops its own. False when the queue refuses it; the caller then answers with the ordinary denial.
        private bool TryHoldPickupRequest(ulong requester, ulong attempt, IList<string> ids, string itemId, int value,
            float x, float y, float z, ActorOperationSessionBinding session, int count, int capacity, object requesterLifetime)
        {
            SaveCutHeldQueue<HeldPickupRequest> held = heldPickups;
            if (held == null || session == null) return false;
            if (held.CountMatching(requester, waiting => waiting.Attempt == attempt) > 0) return true;
            var item = new HeldPickupRequest
            {
                Sender = requester, Attempt = attempt, ReplyIds = ids, ItemId = itemId, Value = value,
                X = x, Y = y, Z = z, Session = session, RequesterLifetime = requesterLifetime, Count = count, Capacity = capacity,
                Lifetime = dropIdentityLifetime
            };
            SaveCutHeldRefusal refusal;
            if (held.TryEnqueue(requester, pickupHoldCycle, item, out refusal)) return true;
            heldPickupRefusals++;
            return false;
        }

        // The host's ask for a member is refused only while one of that member's grants is uncollected and was made
        // within the heuristic window. Host-first: the member's own collect waits for the verdict, so the item hold
        // does not refuse the ask, and a held request never refuses it.
        private bool PreparePickupAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            DropClaimTable book = hostDropClaims;
            if (book == null || !book.HasUncollectedFreshGrantTo(memberSteamId, Time.realtimeSinceStartup,
                    DropClaimPolicy.ClaimTtlSeconds))
                return true;
            refusal = "a pickup granted to this player is not collected yet";
            block = SaveAskBlock.PickupWaiting;
            return false;
        }

        // Replays what waits, oldest first, once the hold is off. The round is decided after it in the same tick.
        private void DrainHeldPickups()
        {
            SaveCutHeldQueue<HeldPickupRequest> held = heldPickups;
            if (held == null || SaveCutItemHold.IsHolding) return;
            int refused = heldPickupRefusals;
            heldPickupRefusals = 0;
            if (refused > 0)
                CoopMod.Logger.LogWarning($"{LogPrefix} {refused} pickup request(s) were refused while the item hold was on.");
            if (!held.HasPending) return;
            int handled = held.Drain(ApplyHeldPickup, pickupHoldCycle, StaleHeldPickup, HandBackHeldPickup,
                () => SaveCutItemHold.IsHolding);
            if (handled > 0)
                CoopMod.Logger.LogDebug($"{LogPrefix} Replayed {handled} held pickup request(s).");
        }

        private bool IsHeldPickupCurrent(HeldPickupRequest item)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null && transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) &&
                ReferenceEquals(current, item.Session) &&
                IsDropClaimRequesterLifetimeCurrent(item.Sender, item.RequesterLifetime) &&
                ReferenceEquals(dropIdentityLifetime, item.Lifetime);
        }

        // Gates, in order: the session and the requester's and drop identity's lifetimes (a stale entry is dropped
        // silently), then the live gates (host role, drop identity current, the sender still a lobby member). A failed
        // gate sends no frame. Then the decision: the drop must still resolve, or the request gets the ordinary denial,
        // never a grant.
        private void ApplyHeldPickup(SaveCutHeldEntry<HeldPickupRequest> entry)
        {
            HeldPickupRequest item = entry.Item;
            if (!IsHeldPickupCurrent(item)) return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!IsHost || !IsOnline || !EnsureDropIdentityLifetimeCurrent() || transport == null ||
                !transport.IsCurrentLobbyMember(new CSteamID(item.Sender)))
                return;
            if (TryResolveClaimedHostDrop(item.ReplyIds, item.ItemId, item.Value, out DropResGameObject drop) &&
                TryQueueHostDropClaim(item.Sender, item.Attempt, item.ReplyIds, CollectKnownClaimIds(drop), drop,
                    item.ItemId, item.Value, item.X, item.Y, item.Z, item.Session, null, item.RequesterLifetime, item.Count, item.Capacity))
                return;
            DenyHeldPickup(item);
        }

        // A held request dropped by the session's end or a replaced cycle is never answered: the requester's own reset
        // rolls back its pending claim.
        private void StaleHeldPickup(SaveCutHeldEntry<HeldPickupRequest> entry) { }

        // A replay that threw is answered with the ordinary denial, once. A fault never grants.
        private void HandBackHeldPickup(SaveCutHeldEntry<HeldPickupRequest> entry, Exception fault)
        {
            DenyHeldPickup(entry.Item);
        }

        private void DenyHeldPickup(HeldPickupRequest item)
        {
            hostDropClaimRound.Withdraw(item.Sender, item.Attempt);
            SendDropClaimResult(new CSteamID(item.Sender), item.Attempt, item.ReplyIds, false, item.RequesterLifetime);
        }

        // Decide every claim queued since the last tick: the clients' requests
        // and the host's own pickups together, in tie-break order. One tick is
        // the whole arbitration window, so an uncontended claim waits at most
        // until the host's next update.
        private void ResolveHostDropClaimRound(float now)
        {
            DropClaimRuntimeState state = dropClaimRuntimeState;
            if (state == null || (state.HostRound.Count == 0 && state.PendingClaims.Count == 0)) return;
            // Phase A SAVECUT: resolving the round is the decision, so it is not taken while the item hold is on. Candidates
            // queued before the hold wait here, and the host's own pending pickups stay pending, until the hold is off.
            if (SaveCutItemHold.IsHolding) return;
            // Every pickup the host itself is waiting on was queued for this
            // round. Whatever happens below, none may stay pending: the host
            // sends itself no retry and no cancel that could clear it later.
            HashSet<PendingDropClaim> own = state.PendingClaims.Count == 0
                ? null : new HashSet<PendingDropClaim>(state.PendingClaims.Values);
            try
            {
                if (state.HostRound.Count == 0) return;
                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding session = null;
                if (transport == null || !transport.TryGetStateReceiverSession(out session) || session == null)
                {
                    // No session, no epoch to rank with. Unanswered clients
                    // retry the same attempt.
                    state.HostRound.Clear();
                    return;
                }
                var awarded = new List<DropResGameObject>();
                state.HostRound.Resolve(state.HostClaims, session.Epoch, now,
                    tag => AdmitDropClaimRoundEntry(tag as DropClaimRoundEntry, session, awarded),
                    (tag, outcome) => PublishDropClaimRoundOutcome(
                        state, tag as DropClaimRoundEntry, outcome, now, awarded),
                    (tag, reason) => CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Dropped a queued drop claim from " +
                        $"{(tag as DropClaimRoundEntry)?.Requester ?? 0UL}: {reason}."));
            }
            finally
            {
                if (own != null)
                    foreach (PendingDropClaim claim in own) RemovePendingDropClaim(state.PendingClaims, claim);
            }
        }

        // A queued claim reaches the table only if nothing it was validated
        // against has changed. A stale one is dropped without a grant and
        // without an answer: a client retries the same attempt, the host's
        // native collector simply tries again. The one exception is a claim
        // that lost to the host's own award earlier in this round. Its drop
        // is gone because the round decided against it, so it is told.
        private bool AdmitDropClaimRoundEntry(DropClaimRoundEntry entry, ActorOperationSessionBinding session,
            List<DropResGameObject> awarded)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (entry == null || transport == null || !ReferenceEquals(session, entry.Session) ||
                !transport.TryGetStateReceiverSession(out var current) || !ReferenceEquals(current, session))
                return false;
            if (!IsHost || !IsOnline || !EnsureDropIdentityLifetimeCurrent() ||
                !ReferenceEquals(dropIdentityLifetime, entry.Lifetime) ||
                !IsSyncSequenceOperationCurrent(entry.SequenceOperation))
                return false;
            if (entry.Local != null) return CanAwardClaim(entry.Local);
            // The roster can still contain a silently released peer, and the
            // numeric Steam ID is reused on rejoin. Pin the accepted request to
            // the release-hook token as well as checking live roster membership.
            if (!IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime) ||
                !transport.IsCurrentLobbyMember(new CSteamID(entry.Requester)) ||
                !IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime))
                return false;
            if (TryResolveClaimedHostDrop(entry.ReplyIds, entry.ItemId, entry.Value, out DropResGameObject drop) &&
                ReferenceEquals(drop, entry.Drop) && !AnyKnownDropRemoved(entry.CanonicalIds) &&
                IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime))
            {
                // A bind offer is deliberately attempt zero, so it must not perform native insertion itself. The winner's
                // next ordinary claim request carries a fresh authenticated attempt; rebind only the exact open durable
                // reservation before the round asks the claim table to decide it as DuplicateOfOwnClaim.
                string dropId = CanonicalDropId(entry.CanonicalIds);
                Func<string, DropRowFacts> rows = dropRowFacts;
                DropClaimTable book = hostDropClaims;
                if (dropId != null && rows != null && book != null)
                {
                    DropRowFacts facts = rows(dropId);
                    if (!IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime) ||
                        !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding stillCurrent) ||
                        !ReferenceEquals(stillCurrent, entry.Session) ||
                        !transport.IsCurrentLobbyMember(new CSteamID(entry.Requester)) ||
                        !IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime) ||
                        !IsSyncSequenceOperationCurrent(entry.SequenceOperation) ||
                        !TryResolveClaimedHostDrop(entry.ReplyIds, entry.ItemId, entry.Value, out DropResGameObject currentDrop) ||
                        !ReferenceEquals(currentDrop, entry.Drop) || AnyKnownDropRemoved(entry.CanonicalIds))
                        return false;
                    if (facts.Judged && facts.State == DropOutcomePolicy.RowReserved && facts.Winner == entry.Requester &&
                        book.HasLiveClaim(entry.CanonicalIds))
                        // A missing bind offer leaves the old attempt intact; the table then answers this fresh request as held.
                        book.TryRebindOpenReservation(entry.Requester, entry.Attempt, entry.CanonicalIds,
                            entry.ItemId, entry.Value, entry.Count, entry.Capacity, entry.Session);
                }
                return true;
            }
            if (awarded.Contains(entry.Drop))
                SendDropClaimResult(new CSteamID(entry.Requester), entry.Attempt, entry.ReplyIds, false,
                    entry.RequesterLifetime);
            return false;
        }

        private void PublishDropClaimRoundOutcome(DropClaimRuntimeState state, DropClaimRoundEntry entry,
            DropClaimOutcome outcome, float now, List<DropResGameObject> awarded)
        {
            if (entry == null) return;
            PendingDropClaim claim = entry.Local;
            if (claim == null)
            {
                if (!IsDropClaimRequesterLifetimeCurrent(entry.Requester, entry.RequesterLifetime))
                {
                    state.HostClaims.CancelUnawarded(entry.Requester, entry.Attempt, entry.CanonicalIds);
                    return;
                }
                // Phase D d-drop3: the reservation is recorded before the grant is answered. A refused record withdraws the
                // grant and answers a refusal, so no member is ever granted a drop the host has not recorded.
                if (outcome == DropClaimOutcome.Granted && !TryReserveHostGrant(entry))
                {
                    state.HostClaims.CancelUnawarded(entry.Requester, entry.Attempt, entry.CanonicalIds);
                    SendDropClaimResult(new CSteamID(entry.Requester), entry.Attempt, entry.ReplyIds, false,
                        entry.RequesterLifetime);
                    return;
                }
                // Phase A WP-14: the grant is bound to the session it is published in, so only a decline from that session can clear it.
                if (outcome == DropClaimOutcome.Granted || outcome == DropClaimOutcome.DuplicateOfOwnClaim)
                    state.HostClaims.BindGrantSession(entry.Requester, entry.Attempt, entry.CanonicalIds, entry.Session);
                SendDropClaimResult(new CSteamID(entry.Requester), entry.Attempt, entry.ReplyIds,
                    outcome == DropClaimOutcome.Granted || outcome == DropClaimOutcome.DuplicateOfOwnClaim,
                    entry.RequesterLifetime);
                return;
            }
            RemovePendingDropClaim(state.PendingClaims, claim);
            if (outcome != DropClaimOutcome.Granted)
            {
                RememberDropClaimDenial(claim.Ids, now);
                return;
            }
            if (ApplyAcceptedDropAward(claim)) awarded.Add(claim.Drop);
            else state.HostClaims.CancelUnawarded(entry.Requester, claim.Attempt, claim.Ids);
        }

        private void TickDropClaims(float now)
        {
            if (!IsHost) RetryPendingMemberPartialSettlements();
            if (IsHost)
            {
                DrainHeldPickups();
                ResolveHostDropClaimRound(now);
                RetryPendingPartialSettlements();
            }
            else
            {
                if (hostDropClaimRound.Count != 0) hostDropClaimRound.Clear();
                RequeryHeldAwards(now);
                SettleHeldAwards(now);
            }
            // Retry the same operation; latency does not prove nobody won.
            // The host's own claims are settled by its round above and never
            // travel: nothing here may send the host a request or a cancel.
            CarryPickupHold carry = IsHost ? null : carryHold;
            if (carry != null && carry.Tick(now)) ExpireCarryClaim(carry);
            var pending = IsHost || pendingDropClaims.Count == 0
                ? null : new HashSet<PendingDropClaim>(pendingDropClaims.Values);
            if (pending != null)
            foreach (var claim in pending)
            {
                if (!(claim.Carry ? CanStartCarryClaim(claim) : CanAwardClaim(claim)))
                {
                    RemovePendingDropClaim(claim);
                    if (claim.Carry) carry?.Abandon();
                    // Pre-grant: no decline here. A grant the host makes for this attempt is declined when its reply
                    // arrives (HandleDropClaimResult), and the cancel withdraws the round entry and any grant already made.
                    SendDropClaimCancel(claim);
                }
                else
                {
                    bool timedOut = DropClaimPolicy.IsExpired(now, claim.RequestedAt, DropClaimPolicy.PendingClaimTimeoutSeconds);
                    if (timedOut)
                    {
                        claim.RequestedAt = now;
                        // Phase D d-drop3: the first timed-out request opens the outcome window (DropOutcomePolicy).
                        if (!claim.Carry && claim.QueryStartedAt < 0f) claim.QueryStartedAt = now;
                    }
                    if (timedOut)
                    {
                        var transport = SteamP2PManager.Instance;
                        if (transport != null) SendDropClaimRequest(transport, claim);
                    }
                    // The result of a timed-out claim is unknown: the member asks the host for its outcome, and never guesses.
                    if (OutcomeQueriesEnabled && !claim.Carry && DropOutcomePolicy.ShouldQuery(now, claim.QueryStartedAt, claim.LastQueryAt))
                    {
                        claim.LastQueryAt = now;
                        SendDropOutcomeQuery(SteamP2PManager.Instance, claim.Attempt, claim.Ids);
                    }
                }
            }
            if (IsHost) hostDropClaims.Sweep(now);
            if (recentDropClaimDenials.Count == 0) return;
            var stale = new List<string>();
            foreach (var pair in recentDropClaimDenials)
                if (DropClaimPolicy.IsExpired(now, pair.Value, DropClaimDenialRememberSeconds)) stale.Add(pair.Key);
            for (int i = 0; i < stale.Count; i++) recentDropClaimDenials.Remove(stale[i]);
        }

        private byte[] ClaimFrame(byte subType, ulong attempt, IList<string> ids,
            Action<BinaryWriter> tail, object sequenceOperation)
        {
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return null;
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion); writer.Write(subType); writer.Write(sequence);
                writer.Write(attempt); writer.Write((ushort)ids.Count);
                for (int i = 0; i < ids.Count; i++) writer.Write(ids[i]);
                tail?.Invoke(writer);
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return null;
                writer.Flush();
                return stream.ToArray();
            }
        }

        private void SendDropClaimRequest(SteamP2PManager transport, PendingDropClaim claim)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            Vector3 pos = GetDropPosition(claim.Drop);
            byte[] frame = ClaimFrame(SubDropClaimRequest, claim.Attempt, claim.Ids, writer =>
            {
                writer.Write(DropClaimPolicy.ClaimRequestVersion);
                writer.Write(claim.ItemId); writer.Write(claim.Value);
                writer.Write(pos.x); writer.Write(pos.y); writer.Write(pos.z);
                writer.Write(claim.Count); writer.Write(claim.Capacity);
            }, sequenceOperation);
            if (frame != null) transport.SendCombatSyncToHost(frame,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private void SendDropClaimCancel(PendingDropClaim claim)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            // Never cancel an old session's attempt in a replacement lobby.
            if (SteamP2PManager.Instance?.TryGetStateReceiverSession(out var current) != true ||
                !ReferenceEquals(current, claim.Session) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            byte[] frame = ClaimFrame(SubDropClaimCancel, claim.Attempt, claim.Ids, null,
                sequenceOperation);
            if (frame != null) SteamP2PManager.Instance.SendCombatSyncToHost(frame,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private void SendDropClaimResult(CSteamID target, ulong attempt, IList<string> ids, bool granted)
            => SendDropClaimResult(target, attempt, ids, granted, null);

        private void SendDropClaimResult(CSteamID target, ulong attempt, IList<string> ids, bool granted,
            object requesterLifetime)
        {
            if (requesterLifetime != null &&
                !IsDropClaimRequesterLifetimeCurrent(target.m_SteamID, requesterLifetime)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            byte[] frame = ClaimFrame(SubDropClaimResult, attempt, ids,
                writer => writer.Write(granted ? (byte)1 : (byte)0), sequenceOperation);
            if (frame != null && (requesterLifetime == null ||
                    IsDropClaimRequesterLifetimeCurrent(target.m_SteamID, requesterLifetime)))
                SteamP2PManager.Instance?.SendCombatSyncToPeer(target, frame, () =>
                    IsSyncSequenceOperationCurrent(sequenceOperation) && (requesterLifetime == null ||
                        IsDropClaimRequesterLifetimeCurrent(target.m_SteamID, requesterLifetime)));
        }

        // Bound by CombatSync when sync is enabled (CombatSync.FloorDrops.cs). Null where only the claim policy is linked.
        internal Func<CSteamID, ulong, IList<string>, string, int, object, int, int, bool> FloorRegistryClaim = null;

        // d-wgo7c: the floor partial relay (a floor drop's partial collect goes to the host and that floor's occupants only, as
        // sub-type 27 does) and the host's registry arbitration of a floor drop it keeps. Bound with FloorRegistryClaim; null
        // where only the claim policy is linked, so a partial collect is then broadcast and a registry one is not arbitrated.
        internal Func<string, DropResGameObject, byte[], object, bool> FloorPartialRelay = null;
        internal Action<ulong, ulong, IList<string>, string, int, int> FloorRegistryPartialCollect = null;

        private void HandleDropClaimRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsHost || !CheckSequence(reader, senderID)) return;
            // Capture immediately after sequence admission and before any later
            // callback-capable session or membership query.
            object requesterLifetime = GetDropClaimRequesterLifetime(senderID.m_SteamID);
            if (requesterLifetime == null) return;
            ulong attempt = reader.ReadUInt64();
            if (attempt == 0 || !DropClaimPolicy.TryReadClaimIds(reader, out var ids)) return;
            if (reader.ReadByte() != DropClaimPolicy.ClaimRequestVersion) return;
            string itemId = BoundedBinaryReads.ReadString(reader);
            int value = reader.ReadInt32();
            float x = reader.ReadSingle(), y = reader.ReadSingle(), z = reader.ReadSingle();
            int count = reader.ReadInt32();
            int capacity = reader.ReadInt32();
            if (reader.BaseStream.Position != reader.BaseStream.Length) return;
            bool valid = !string.IsNullOrEmpty(itemId) && itemId.Length <= DropClaimPolicy.MaxItemIdLength && value > 0 &&
                DropClaimPolicy.IsFinite(x) && DropClaimPolicy.IsFinite(y) && DropClaimPolicy.IsFinite(z);
            // The session query can run callbacks, so it comes before the
            // drop is resolved and nothing callback-capable follows it.
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = null;
            valid = valid && transport != null && transport.TryGetStateReceiverSession(out session);
            if (!IsDropClaimRequesterLifetimeCurrent(senderID.m_SteamID, requesterLifetime))
                return;
            DropResGameObject drop = null;
            // A valid request is not answered here. It waits for the round the
            // host decides on its next tick, together with every other claim
            // of that tick, so that arrival order inside the tick decides
            // nothing.
            if (valid && TryResolveClaimedHostDrop(ids, itemId, value, out drop))
            {
                // Decision W-D4: a claimant beyond the reach bound is refused whole. It is never held or queued, so the
                // refusal below is the only answer it gets and it changes nothing else.
                if (IsClaimantInDropReach(senderID.m_SteamID, null, drop))
                {
                    // Phase A SAVECUT: while the item hold is on, or a held request waits, the admitted request is held and
                    // nothing is decided. Replay decides it through the round. A refused hold falls through to the denial.
                    if (SaveCutItemHold.IsHolding || HasHeldPickups())
                    {
                        if (TryHoldPickupRequest(senderID.m_SteamID, attempt, ids, itemId, value, x, y, z, session, count, capacity,
                                requesterLifetime))
                            return;
                    }
                    else if (TryQueueHostDropClaim(senderID.m_SteamID, attempt, ids, CollectKnownClaimIds(drop), drop,
                            itemId, value, x, y, z, session, null, requesterLifetime, count, capacity))
                        return;
                }
            }
            // A floor drop the host is not on is granted from the floor registry (note DX). Any other request is refused here.
            if (valid && FloorRegistryClaim != null &&
                FloorRegistryClaim(senderID, attempt, ids, itemId, value, requesterLifetime, count, capacity))
                return;
            // Refused now: a copy of the same attempt still waiting in the
            // round must not be granted after this denial.
            hostDropClaimRound.Withdraw(senderID.m_SteamID, attempt);
            SendDropClaimResult(senderID, attempt, ids, false, requesterLifetime);
        }

        private void HandleDropClaimResult(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || IsHost ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(senderID) ||
                !CheckSequence(reader, senderID)) return;
            ulong attempt = reader.ReadUInt64();
            if (!DropClaimPolicy.TryReadClaimIds(reader, out var ids)) return;
            byte flag = reader.ReadByte();
            if (flag > 1 || reader.BaseStream.Position != reader.BaseStream.Length) return;
            PendingDropClaim claim = FindPendingDropClaim(ids);
            if (claim == null || attempt != claim.Attempt)
            {
                // Phase A WP-14: a grant this member no longer waits for is declined, so the host releases it from the
                // uncollected-grant cap at once. A refusal names no grant and needs no report.
                // Phase D d-drop3: an award this member already applied (its receipt is held) is never declined, because the
                // decline would release the reservation the member is still settling.
                if (flag == 1 && !HoldsMemberAward(ids, attempt)) SendDropClaimDecline(attempt, ids, null);
                return;
            }
            RemovePendingDropClaim(claim);
            if (claim.Carry)
            {
                HandleCarryClaimResult(claim, flag);
                return;
            }
            if (flag == 1)
            {
                // Phase A WP-14: a granted claim this member does not apply is declined, not cancelled. The decline is the
                // authenticated report that clears the grant from the host's cap; a collect report clears it otherwise.
                // Phase D d-drop3: the apply writes its applied-award receipt first (TryApplyMemberAward).
                if (!TryApplyMemberAward(claim)) SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);
            }
            else RememberDropClaimDenial(ids, Time.realtimeSinceStartup);
        }

        // Phase A WP-14: the host's authenticated decline of one granted claim. Only this sender's grant of this attempt, in
        // this session, is retired. Anything else is refused with no answer, and the timer stays the fallback.
        private void HandleDropClaimDecline(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsHost || !CheckSequence(reader, senderID)) return;
            ulong attempt = reader.ReadUInt64();
            if (!DropClaimPolicy.TryReadClaimIds(reader, out var ids) ||
                reader.BaseStream.Position != reader.BaseStream.Length) return;
            if (attempt == 0UL)
            {
                HandleOpenReservationDecline(senderID, ids);
                return;
            }
            DropClaimTable book = hostDropClaims;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (book == null || transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session))
                return;
            // The grant is recorded under the host's canonical ids, so the member's ids are resolved to the host's drop first,
            // exactly as a cancel resolves them. An unknown or unusable drop names no grant and clears nothing.
            for (int i = 0; i < ids.Count; i++)
                if (dropsByNetId.TryGetValue(ids[i], out var drop) && IsUsableDrop(drop))
                {
                    List<string> canonical = CollectKnownClaimIds(drop);
                    // Phase D d-drop3: the release is recorded before the grant is retired, and only a decline the claim book
                    // would accept is recorded at all.
                    if (!book.IsDeclinableGrant(senderID.m_SteamID, attempt, canonical, session) ||
                        !ReleaseHostGrantDurably(senderID.m_SteamID, attempt, canonical)) return;
                    book.TryDeclineGrant(senderID.m_SteamID, attempt, canonical, session);
                    return;
                }
        }

        // Phase A WP-14: the member's report that it does not collect a granted claim. It carries the claim as a cancel does.
        // The member sends it only in its current session; when expected is given, only in that session.
        private void SendDropClaimDecline(ulong attempt, IList<string> ids, ActorOperationSessionBinding expected)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || attempt == 0UL || ids == null || ids.Count == 0) return;
            if (!transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) || current == null ||
                (expected != null && !ReferenceEquals(current, expected)))
                return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            byte[] frame = ClaimFrame(SubDropClaimDecline, attempt, ids, null, sequenceOperation);
            if (frame != null) transport.SendCombatSyncToHost(frame,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private void HandleDropClaimCancel(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsHost || !CheckSequence(reader, senderID)) return;
            ulong attempt = reader.ReadUInt64();
            if (attempt == 0 || !DropClaimPolicy.TryReadClaimIds(reader, out var ids) ||
                reader.BaseStream.Position != reader.BaseStream.Length) return;
            // A cancel can reach the host before the round that holds its
            // request is decided. Granting that request afterwards would
            // reserve the drop for an attempt its claimant has abandoned.
            hostDropClaimRound.Withdraw(senderID.m_SteamID, attempt);
            // Phase A SAVECUT: a held request of the same attempt is withdrawn too, so an abandoned attempt is never
            // granted after the hold.
            SaveCutHeldQueue<HeldPickupRequest> held = heldPickups;
            if (held != null) held.RemoveMatching(senderID.m_SteamID, waiting => waiting.Attempt == attempt);
            for (int i = 0; i < ids.Count; i++)
                if (dropsByNetId.TryGetValue(ids[i], out var drop) && IsUsableDrop(drop))
                {
                    List<string> canonical = CollectKnownClaimIds(drop);
                    // Phase D d-drop3: an unawarded grant is released in the records before the claim book forgets it.
                    if (!ReleaseHostGrantDurably(senderID.m_SteamID, attempt, canonical)) return;
                    hostDropClaims.CancelUnawarded(senderID.m_SteamID, attempt, canonical);
                    return;
                }
        }

        private void BindDropClaimRuntimeState(DropClaimRuntimeState state)
        {
            dropClaimRuntimeState = state;
        }

        // ---- The collect frame (sub-type 3) -------------------------------

        // A refused collect logs at most this many lines while sync is on, so a
        // peer sending them cannot turn the refusals into a log flood.
        private const int MaxRefusedDropCollectWarnings = 16;
        private int refusedDropCollectWarnings;

        private void ResetDropCollectAdmissionWarnings() => refusedDropCollectWarnings = 0;

        /// <summary>
        /// Judges one drop-collect frame before anything it names is resolved,
        /// removed, tombstoned or granted. The arbiter (the host) applies it only
        /// from the peer its claim round granted the drop to, so a pickup that
        /// lost the round, a forged frame and a stale one change nothing there. A
        /// member receiver cannot see the arbiter's book and applies a member's
        /// frame as before. A refusal changes nothing and logs.
        /// </summary>
        private DropCollectVerdict AdmitRemoteDropCollect(CSteamID sender, string netId, string itemId) =>
            AdmitRemoteDropCollect(sender, netId, itemId, -1, out _, out _);

        private DropCollectVerdict AdmitRemoteDropCollect(CSteamID sender, string netId, string itemId, int value,
            out DropResGameObject exactTarget, out DropCollectClaimState claim)
        {
            exactTarget = null;
            bool canonical = DropClaimPolicy.IsSaneClaimId(netId);
            bool arbiter = IsHost;
            // The arbiter reads its book only inside a current drop identity
            // lifetime; without one it cannot tell a granted pickup from a forged
            // one, so it applies nothing.
            bool bookReadable = !arbiter || !canonical || EnsureDropIdentityLifetimeCurrent();
            string claimItemId = null;
            int claimValue = 0;
            claim = arbiter && canonical && bookReadable
                ? ClaimStateForCollect(sender, netId, out claimItemId, out claimValue)
                : DropCollectClaimState.Unclaimed;
            bool exactTracked = arbiter && canonical && bookReadable &&
                TryGetExactTrackedCollect(netId, itemId, value, out exactTarget);
            bool claimContentMatches = claim == DropCollectClaimState.HeldBySender && exactTracked &&
                string.Equals(claimItemId, exactTarget.res.id, StringComparison.Ordinal) &&
                (value < 0 || claimValue == exactTarget.res.value);
            DropCollectVerdict verdict = bookReadable
                ? (arbiter && canonical && claim == DropCollectClaimState.HeldBySender && !claimContentMatches
                    ? DropCollectVerdict.Refuse
                    : DropCollectAdmission.Decide(
                        arbiter,
                        !arbiter && SteamP2PManager.IsExactCurrentLobbyOwner(sender),
                        canonical,
                        claim,
                        arbiter && canonical && claim == DropCollectClaimState.Unclaimed && exactTracked &&
                            IsCarryClassItem(exactTarget?.res?.id),
                        arbiter && canonical && IsDropReservedToOtherMember(netId, sender)))
                : DropCollectVerdict.Refuse;
            if (verdict == DropCollectVerdict.Refuse && refusedDropCollectWarnings < MaxRefusedDropCollectWarnings)
            {
                refusedDropCollectWarnings++;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused DropCollect from {sender}: " +
                    (!canonical ? "the frame names no canonical drop id"
                        : !bookReadable ? "no current drop identity lifetime to read the claim book in"
                        : claim == DropCollectClaimState.HeldByOther ? "another peer won the pickup"
                        : "the sender holds no claim on the drop") +
                    $" (net_id='{netId}', item='{itemId}')");
            }
            return verdict;
        }

        // Carry-class frames bypass native CollectDrop and therefore have no
        // claim round. Their exemption is safe only when the canonical id still
        // names a live object in this identity lifetime and the frame's item id
        // is the exact item on that object. A body-supplied carry id must never
        // bless an ordinary tracked drop.
        private bool TryGetExactTrackedCollect(string netId, string itemId, int value,
            out DropResGameObject drop)
        {
            drop = null;
            if (string.IsNullOrEmpty(itemId) || !DropClaimPolicy.IsSaneClaimId(netId) ||
                !dropsByNetId.TryGetValue(netId, out DropResGameObject found) || !IsUsableDrop(found) ||
                !string.Equals(found.res.id, itemId, StringComparison.Ordinal) ||
                (value >= 0 && found.res.value != value))
                return false;
            drop = found;
            return true;
        }

        // The arbiter's book for the drop a collect frame names. Read-only: no
        // id is allocated, nothing is matched by position and nothing is
        // registered, so a refused frame leaves no trace in the identity maps.
        // The frame's id and every other id the host maps to the same object
        // are asked, because the claim was recorded under the host's own ids.
        private DropCollectClaimState ClaimStateForCollect(CSteamID sender, string netId,
            out string claimItemId, out int claimValue)
        {
            claimItemId = null;
            claimValue = 0;
            DropClaimTable book = hostDropClaims;
            if (book == null || string.IsNullOrEmpty(netId))
                return DropCollectClaimState.Unclaimed;
            var ids = new List<string>(DropClaimPolicy.MaxIdsPerRequest) { netId };
            if (dropsByNetId.TryGetValue(netId, out DropResGameObject known) && known != null)
            {
                foreach (var pair in dropsByNetId)
                {
                    if (ids.Count >= DropClaimPolicy.MaxIdsPerRequest) break;
                    if (ReferenceEquals(pair.Value, known) && !ids.Contains(pair.Key)) ids.Add(pair.Key);
                }
            }
            if (removedDropNetIds.Contains(netId) || book.HasTombstone(ids))
                return DropCollectClaimState.AlreadyRemoved;
            if (!book.TryGetLiveClaimIdentity(ids, out ulong holder, out claimItemId, out claimValue))
                return DropCollectClaimState.Unclaimed;
            return holder == sender.m_SteamID
                ? DropCollectClaimState.HeldBySender
                : DropCollectClaimState.HeldByOther;
        }
    }

    /// <summary>
    /// P2A-S30. Which of a member's held award receipts are asked about again while a session runs, and when. Pure state
    /// with the clock passed in: a receipt is asked about five seconds after it was first seen, then every fifteen seconds,
    /// at most <see cref="MaximumQueries"/> times. Nothing here sends or removes anything.
    /// </summary>
    internal sealed class HeldAwardSettler
    {
        internal const float FirstQuerySeconds = 5f;
        internal const float RepeatSeconds = 15f;
        internal const int MaximumQueries = 6;

        private sealed class Track
        {
            internal float FirstSeen;
            internal float LastQuery;
            internal int Queries;
        }

        private readonly Dictionary<string, Track> tracks = new Dictionary<string, Track>(StringComparer.Ordinal);

        internal int TrackedCount => tracks.Count;

        internal void Reset() => tracks.Clear();

        /// <summary>
        /// The receipts to ask about now. An offered award (attempt zero) and an award whose drop remainder is still held
        /// on this machine are never due. A receipt that is no longer held is forgotten.
        /// </summary>
        internal List<MemberAwardReceipt> Due(float now, IList<MemberAwardReceipt> held, Func<string, bool> remainderHere)
        {
            var due = new List<MemberAwardReceipt>();
            var live = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; held != null && i < held.Count; i++)
            {
                MemberAwardReceipt entry = held[i];
                if (entry.Attempt == 0UL || entry.DropId == null) continue;
                string key = entry.DropId + "#" + entry.Attempt.ToString(CultureInfo.InvariantCulture);
                live.Add(key);
                if (remainderHere != null && remainderHere(entry.DropId)) continue;
                if (!tracks.TryGetValue(key, out Track track))
                {
                    tracks[key] = new Track { FirstSeen = now, LastQuery = now };
                    continue;
                }
                if (track.Queries >= MaximumQueries) continue;
                float since = track.Queries == 0 ? track.FirstSeen : track.LastQuery;
                float wait = track.Queries == 0 ? FirstQuerySeconds : RepeatSeconds;
                if (now - since < wait) continue;
                track.LastQuery = now;
                track.Queries++;
                due.Add(entry);
            }
            if (tracks.Count != 0)
            {
                var gone = new List<string>();
                foreach (string key in tracks.Keys)
                    if (!live.Contains(key)) gone.Add(key);
                for (int i = 0; i < gone.Count; i++) tracks.Remove(gone[i]);
            }
            return due;
        }
    }
}
