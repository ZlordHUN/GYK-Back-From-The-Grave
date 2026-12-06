using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private bool inventorySyncGuardedEgressActive;
        private bool inventorySyncGuardedEgressInvalidated;

        private sealed class InventorySyncEgressPin
        {
            internal SteamP2PManager Manager;
            internal OnlineCoopManager Online;
            internal SteamLobbyManager Lobby;
            internal ReliableTransport Reliable;
            internal ActorOperationSessionBinding Session;
            internal ActorOperationSessionRole Role;
            internal CSteamID Except;
            internal bool HasExcept;
            internal ulong RequiredRecipientSteamId;
            internal bool ExactPeerSend;
            internal List<CSteamID> ExpectedRecipients;
        }

        private sealed class InventorySyncEgressRoster
        {
            internal readonly List<ulong> Members = new List<ulong>(4);
            internal readonly List<CSteamID> Recipients = new List<CSteamID>(3);
        }

        /// <summary>
        /// Capture the installed application binding before producer code makes
        /// callback-capable Steam queries. This is identity capture only, not
        /// authorization to send; callers must compare the same reference after
        /// their live admission reads and use an appropriate guarded send API.
        /// </summary>
        internal bool TryCaptureStateReceiverSessionBinding(
            out ActorOperationSessionBinding binding)
        {
            binding = null;
            ActorOperationSessionBinding captured = worldEntrySession;
            if (captured == null || !ReferenceEquals(_instance, this) ||
                !ActorOperationSession.TryGetCurrent(
                    captured.LobbyId,
                    captured.LocalActorSteamId,
                    captured.HostSteamId,
                    out ActorOperationSessionBinding current,
                    out _) ||
                !ReferenceEquals(current, captured) ||
                !ReferenceEquals(worldEntrySession, captured) ||
                !ReferenceEquals(_instance, this))
                return false;
            binding = captured;
            return true;
        }

        /// <summary>
        /// Queue one bounded client InventorySync proposal to the host bound by
        /// <paramref name="expectedSession"/>. A true result means only that the
        /// captured reliable queue admitted the frame; it is not a delivery or
        /// application receipt.
        /// </summary>
        public bool TrySendInventorySyncToHostGuarded(
            byte[] payload,
            ActorOperationSessionBinding expectedSession,
            Func<bool> isCurrent)
        {
            return TrySendInventorySyncToHostGuarded(
                payload, expectedSession, isCurrent, isCurrent);
        }

        /// <summary>
        /// Queue one bounded client InventorySync proposal with separate proofs
        /// for synchronous admission and later reliable dispatch. The admission
        /// proof may belong to a producer invocation; the dispatch proof must
        /// retain the exact payload's lifetime until its route becomes ready.
        /// </summary>
        public bool TrySendInventorySyncToHostGuarded(
            byte[] payload,
            ActorOperationSessionBinding expectedSession,
            Func<bool> isCurrent,
            Func<bool> isCurrentAtDispatch)
        {
            if (inventorySyncGuardedEgressActive)
            {
                inventorySyncGuardedEgressInvalidated = true;
                return false;
            }
            if (payload == null || isCurrent == null || isCurrentAtDispatch == null ||
                !TryFreezeInventorySyncPayload(payload, expectedSession,
                    hostBroadcast: false, hostPeerSend: false,
                    out byte[] frozen, out ulong requiredRecipientSteamId))
                return false;

            inventorySyncGuardedEgressActive = true;
            inventorySyncGuardedEgressInvalidated = false;
            try
            {
                if (!TryPinInventorySyncEgress(expectedSession, hostBroadcast: false,
                    exactPeerSend: false, except: null, requiredRecipientSteamId,
                    out InventorySyncEgressPin pin))
                    return false;

                var initial = new InventorySyncEgressRoster();
                if (!TryReadInventorySyncEgressRoster(pin, initial) ||
                    initial.Recipients.Count != 1 ||
                    initial.Recipients[0].m_SteamID != expectedSession.HostSteamId)
                    return false;
                pin.ExpectedRecipients = initial.Recipients;

                byte[] frame = CreateInventorySyncFrame(frozen);
                if (frame == null || !IsInventorySyncEgressPinCurrent(pin))
                    return false;

                bool sameCallbackAdmissionPassSkipped = false;
                Func<bool> admissionCurrent = () =>
                {
                    return IsInventorySyncEgressQueueGuardCurrent(
                        pin, initial, isCurrent, hostBroadcast: false);
                };
                Func<bool> dispatchCurrent = () =>
                {
                    Func<bool> messageCurrent = isCurrentAtDispatch;
                    if (ReferenceEquals(isCurrent, isCurrentAtDispatch) &&
                        !sameCallbackAdmissionPassSkipped)
                    {
                        // The one-guard API already ran this exact producer
                        // proof as the terminal admission callback. Preserve its
                        // historical single admission call while still checking
                        // the egress pin/cohort here; the retained callback runs
                        // again on a later flush.
                        sameCallbackAdmissionPassSkipped = true;
                        messageCurrent = () => true;
                    }
                    return IsInventorySyncEgressDispatchCurrent(
                        pin, initial, messageCurrent, hostBroadcast: false);
                };

                // Reliable performs callback-capable peer-route checks before
                // this guard. Re-read the authenticated destination/cohort there,
                // then let the caller's passive operation proof be the last
                // callback before the terminal passive binding check.
                return pin.Reliable.TryQueueGuardedBatch(
                    initial.Recipients,
                    frame,
                    0,
                    admissionCurrent,
                    dispatchCurrent);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                inventorySyncGuardedEgressActive = false;
                inventorySyncGuardedEgressInvalidated = false;
            }
        }

        /// <summary>
        /// Queue one bounded host InventorySync response to exactly one admitted
        /// peer. The recipient is pinned in the roster and rechecked when the
        /// reliable queue later dispatches the message.
        /// </summary>
        public bool TrySendInventorySyncToPeerGuarded(
            byte[] payload,
            ActorOperationSessionBinding expectedSession,
            CSteamID peer,
            Func<bool> isCurrent,
            Func<bool> isCurrentAtDispatch)
        {
            if (inventorySyncGuardedEgressActive)
            {
                inventorySyncGuardedEgressInvalidated = true;
                return false;
            }
            if (payload == null || peer == CSteamID.Nil || isCurrent == null ||
                isCurrentAtDispatch == null || expectedSession == null ||
                expectedSession.Role != ActorOperationSessionRole.Host ||
                peer.m_SteamID == expectedSession.LocalActorSteamId ||
                !TryFreezeInventorySyncPayload(payload, expectedSession,
                    hostBroadcast: false, hostPeerSend: true,
                    out byte[] frozen, out ulong _))
                return false;

            inventorySyncGuardedEgressActive = true;
            inventorySyncGuardedEgressInvalidated = false;
            try
            {
                if (!TryPinInventorySyncEgress(expectedSession,
                    hostBroadcast: false, exactPeerSend: true, except: null,
                    requiredRecipientSteamId: peer.m_SteamID,
                    out InventorySyncEgressPin pin))
                    return false;

                var initial = new InventorySyncEgressRoster();
                if (!TryReadInventorySyncEgressRoster(pin, initial) ||
                    initial.Recipients.Count != 1 ||
                    initial.Recipients[0] != peer)
                    return false;
                pin.ExpectedRecipients = initial.Recipients;

                byte[] frame = CreateInventorySyncFrame(frozen);
                if (frame == null || !IsInventorySyncEgressPinCurrent(pin))
                    return false;

                bool sameCallbackAdmissionPassSkipped = false;
                Func<bool> admissionCurrent = () =>
                    IsInventorySyncEgressQueueGuardCurrent(
                        pin, initial, isCurrent, hostBroadcast: true);
                Func<bool> dispatchCurrent = () =>
                {
                    Func<bool> messageCurrent = isCurrentAtDispatch;
                    if (ReferenceEquals(isCurrent, isCurrentAtDispatch) &&
                        !sameCallbackAdmissionPassSkipped)
                    {
                        sameCallbackAdmissionPassSkipped = true;
                        messageCurrent = () => true;
                    }
                    return IsInventorySyncEgressDispatchCurrent(
                        pin, initial, messageCurrent, hostBroadcast: true);
                };

                return pin.Reliable.TryQueueGuardedBatch(
                    initial.Recipients, frame, 0, admissionCurrent,
                    dispatchCurrent);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                inventorySyncGuardedEgressActive = false;
                inventorySyncGuardedEgressInvalidated = false;
            }
        }

        /// <summary>
        /// Queue one bounded host-canonical InventorySync snapshot to the exact
        /// currently eligible lobby cohort, optionally excluding one peer. A
        /// true result is queue admission only, not delivery or application.
        /// </summary>
        public bool TryBroadcastInventorySyncGuarded(
            byte[] payload,
            ActorOperationSessionBinding expectedSession,
            Func<bool> isCurrent,
            CSteamID? except = null)
        {
            return TryBroadcastInventorySyncGuarded(
                payload, expectedSession, isCurrent, isCurrent, except);
        }

        /// <summary>
        /// Queue one bounded host-canonical InventorySync snapshot with separate
        /// proofs for synchronous admission and later reliable dispatch. The
        /// dispatch proof must remain valid until the exact queued message is
        /// sent or retired.
        /// </summary>
        public bool TryBroadcastInventorySyncGuarded(
            byte[] payload,
            ActorOperationSessionBinding expectedSession,
            Func<bool> isCurrent,
            Func<bool> isCurrentAtDispatch,
            CSteamID? except = null)
        {
            if (inventorySyncGuardedEgressActive)
            {
                inventorySyncGuardedEgressInvalidated = true;
                return false;
            }
            if (payload == null || isCurrent == null || isCurrentAtDispatch == null ||
                !TryFreezeInventorySyncPayload(payload, expectedSession,
                    hostBroadcast: true, hostPeerSend: false,
                    out byte[] frozen, out ulong requiredRecipientSteamId))
                return false;

            inventorySyncGuardedEgressActive = true;
            inventorySyncGuardedEgressInvalidated = false;
            try
            {
                if (!TryPinInventorySyncEgress(expectedSession, hostBroadcast: true,
                    exactPeerSend: false, except, requiredRecipientSteamId,
                    out InventorySyncEgressPin pin))
                    return false;

                var initial = new InventorySyncEgressRoster();
                if (!TryReadInventorySyncEgressRoster(pin, initial))
                    return false;
                pin.ExpectedRecipients = initial.Recipients;

                byte[] frame = CreateInventorySyncFrame(frozen);
                if (frame == null || !IsInventorySyncEgressPinCurrent(pin))
                    return false;

                bool sameCallbackAdmissionPassSkipped = false;
                Func<bool> admissionCurrent = () =>
                {
                    return IsInventorySyncEgressQueueGuardCurrent(
                        pin, initial, isCurrent, hostBroadcast: true);
                };
                Func<bool> dispatchCurrent = () =>
                {
                    Func<bool> messageCurrent = isCurrentAtDispatch;
                    if (ReferenceEquals(isCurrent, isCurrentAtDispatch) &&
                        !sameCallbackAdmissionPassSkipped)
                    {
                        sameCallbackAdmissionPassSkipped = true;
                        messageCurrent = () => true;
                    }
                    return IsInventorySyncEgressDispatchCurrent(
                        pin, initial, messageCurrent, hostBroadcast: true);
                };

                // The reliable queue supports an empty destination batch. Keep
                // that valid for a solo host; its guarded queue proof still has
                // to pass before it reports admission.
                return pin.Reliable.TryQueueGuardedBatch(
                    initial.Recipients,
                    frame,
                    0,
                    admissionCurrent,
                    dispatchCurrent);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                inventorySyncGuardedEgressActive = false;
                inventorySyncGuardedEgressInvalidated = false;
            }
        }

        private bool TryPinInventorySyncEgress(
            ActorOperationSessionBinding expectedSession,
            bool hostBroadcast,
            bool exactPeerSend,
            CSteamID? except,
            ulong requiredRecipientSteamId,
            out InventorySyncEgressPin pin)
        {
            pin = null;
            if (expectedSession == null ||
                expectedSession.Role != (hostBroadcast || exactPeerSend
                    ? ActorOperationSessionRole.Host
                    : ActorOperationSessionRole.Client) ||
                (requiredRecipientSteamId != 0 &&
                 ((!hostBroadcast && !exactPeerSend) ||
                  requiredRecipientSteamId == expectedSession.LocalActorSteamId)))
                return false;

            // Capture every managed incarnation before asking Steam about
            // account, owner or membership. Never discover/adopt another
            // manager or reliable transport after those queries.
            SteamP2PManager manager = this;
            ActorOperationSessionBinding session = worldEntrySession;
            ReliableTransport reliable = Reliable;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            var candidate = new InventorySyncEgressPin
            {
                Manager = manager,
                Online = online,
                Lobby = lobby,
                Reliable = reliable,
                Session = expectedSession,
                Role = expectedSession.Role,
                ExactPeerSend = exactPeerSend,
                HasExcept = except.HasValue,
                Except = except.GetValueOrDefault(),
                RequiredRecipientSteamId = requiredRecipientSteamId
            };

            if (!IsInventorySyncEgressPinCurrent(candidate) ||
                !TryReadInventorySyncLiveIdentity(candidate, out ulong localSteamId,
                    out ulong ownerSteamId) ||
                localSteamId != expectedSession.LocalActorSteamId ||
                ownerSteamId != expectedSession.HostSteamId ||
                ((hostBroadcast || exactPeerSend) &&
                 localSteamId != ownerSteamId) ||
                (!hostBroadcast && !exactPeerSend &&
                 localSteamId == ownerSteamId) ||
                !IsInventorySyncEgressPinCurrent(candidate))
                return false;

            // Confirm the application binding still denotes these native IDs;
            // this lookup is process-local and does not query Steam.
            if (!ActorOperationSession.TryGetCurrent(
                    expectedSession.LobbyId,
                    localSteamId,
                    ownerSteamId,
                    out ActorOperationSessionBinding current,
                    out _) ||
                !ReferenceEquals(current, expectedSession) ||
                !IsInventorySyncEgressPinCurrent(candidate))
                return false;

            pin = candidate;
            return true;
        }

        private bool TryReadInventorySyncEgressRoster(
            InventorySyncEgressPin pin,
            InventorySyncEgressRoster result)
        {
            if (pin == null || result == null ||
                !IsInventorySyncEgressPinCurrent(pin))
                return false;

            int count = pin.Lobby.GetLobbyMemberCount();
            if (!IsInventorySyncEgressPinCurrent(pin) ||
                count < (pin.Role == ActorOperationSessionRole.Host ? 1 : 2) ||
                count > 4)
                return false;

            var seen = new HashSet<ulong>();
            CSteamID lobbyId = new CSteamID(pin.Session.LobbyId);
            for (int index = 0; index < count; index++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, index);
                if (!IsInventorySyncEgressPinCurrent(pin) ||
                    member == CSteamID.Nil || !seen.Add(member.m_SteamID))
                    return false;
                result.Members.Add(member.m_SteamID);
            }

            int confirmedCount = pin.Lobby.GetLobbyMemberCount();
            if (!IsInventorySyncEgressPinCurrent(pin) || confirmedCount != count ||
                !seen.Contains(pin.Session.LocalActorSteamId) ||
                !seen.Contains(pin.Session.HostSteamId))
                return false;

            // Host broadcasts preserve the legacy eligible-peer behavior:
            // unknown, incompatible, unreleased-admission and explicitly
            // excluded members are not recipients. A client request has exactly
            // one required recipient and fails closed if the host is not admitted.
            if (pin.Role == ActorOperationSessionRole.Client)
            {
                CSteamID host = new CSteamID(pin.Session.HostSteamId);
                if (!pin.Lobby.IsPeerCompatibilityValidated(host) ||
                    !IsInventorySyncEgressPinCurrent(pin) ||
                    !pin.Lobby.HasCachedPeerCompatibility(host.m_SteamID) ||
                    !HasCompletedLobbyPeerAdmission(host) ||
                    !IsInventorySyncEgressPinCurrent(pin) ||
                    IsPeerReleased(host) ||
                    !IsInventorySyncEgressPinCurrent(pin))
                    return false;
                result.Recipients.Add(host);
            }
            else
            {
                for (int index = 0; index < result.Members.Count; index++)
                {
                    ulong memberId = result.Members[index];
                    if (memberId == pin.Session.LocalActorSteamId)
                        continue;
                    if (pin.ExactPeerSend &&
                        memberId != pin.RequiredRecipientSteamId)
                        continue;

                    CSteamID peer = new CSteamID(memberId);
                    if (pin.HasExcept && peer == pin.Except)
                        continue;

                    bool compatible = pin.Lobby.IsPeerCompatibilityValidated(peer);
                    if (!IsInventorySyncEgressPinCurrent(pin))
                        return false;
                    if (!compatible)
                        continue;

                    bool cachedCompatibility = pin.Lobby.HasCachedPeerCompatibility(memberId);
                    if (!IsInventorySyncEgressPinCurrent(pin))
                        return false;
                    bool completedAdmission = HasCompletedLobbyPeerAdmission(peer);
                    if (!IsInventorySyncEgressPinCurrent(pin))
                        return false;
                    bool released = IsPeerReleased(peer);
                    if (!IsInventorySyncEgressPinCurrent(pin))
                        return false;
                    if (!cachedCompatibility || !completedAdmission || released)
                        continue;

                    result.Recipients.Add(peer);
                }
            }

            result.Recipients.Sort((left, right) =>
                left.m_SteamID.CompareTo(right.m_SteamID));

            // Compatibility checks can invoke Steam APIs and re-enter lobby
            // callbacks. Confirm that the complete raw roster did not change
            // while recipients were selected.
            int finalCount = pin.Lobby.GetLobbyMemberCount();
            if (!IsInventorySyncEgressPinCurrent(pin) || finalCount != count)
                return false;
            var confirmed = new HashSet<ulong>();
            for (int index = 0; index < count; index++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, index);
                if (!IsInventorySyncEgressPinCurrent(pin) ||
                    member == CSteamID.Nil || !confirmed.Add(member.m_SteamID))
                    return false;
            }
            if (confirmed.Count != seen.Count || !confirmed.SetEquals(seen) ||
                pin.Lobby.GetLobbyMemberCount() != count ||
                !IsInventorySyncEgressPinCurrent(pin) ||
                !TryReadInventorySyncLiveIdentity(pin, out ulong finalLocalSteamId,
                    out ulong finalOwnerSteamId) ||
                finalLocalSteamId != pin.Session.LocalActorSteamId ||
                finalOwnerSteamId != pin.Session.HostSteamId ||
                !IsInventorySyncEgressPinCurrent(pin))
                return false;

            return true;
        }

        private bool IsInventorySyncEgressQueueGuardCurrent(
            InventorySyncEgressPin pin,
            InventorySyncEgressRoster expected,
            Func<bool> isCurrent,
            bool hostBroadcast)
        {
            if (pin == null || expected == null || isCurrent == null)
                return false;

            var current = new InventorySyncEgressRoster();
            if (!TryReadInventorySyncEgressRoster(pin, current) ||
                !SameInventorySyncEgressMembers(expected.Members, current.Members) ||
                !SameInventorySyncEgressPeers(expected.Recipients, current.Recipients))
                return false;

            // This callback belongs to the producer's pinned operation and is
            // contractually passive. It is deliberately after every native
            // account/owner/member/compatibility query. Revalidate all exact
            // bindings after it, immediately before Reliable's no-callback
            // enqueue section.
            bool producerCurrent;
            try { producerCurrent = isCurrent(); }
            catch (Exception) { return false; }
            if (!producerCurrent)
                return false;

            return IsInventorySyncEgressPinCurrent(pin) &&
                pin.Role == (hostBroadcast
                    ? ActorOperationSessionRole.Host
                    : ActorOperationSessionRole.Client) &&
                (!hostBroadcast || pin.Session.LocalActorSteamId == pin.Session.HostSteamId) &&
                (hostBroadcast ||
                    (expected.Recipients.Count == 1 &&
                     expected.Recipients[0].m_SteamID == pin.Session.HostSteamId));
        }

        private bool IsInventorySyncEgressDispatchCurrent(
            InventorySyncEgressPin pin,
            InventorySyncEgressRoster expected,
            Func<bool> isCurrentAtDispatch,
            bool hostBroadcast)
        {
            if (pin == null || expected == null || isCurrentAtDispatch == null)
                return false;

            // Unlike the admission callback, this proof runs later from the
            // reliable route flush. Re-read the exact native roster and actor
            // identity before consulting the message-specific passive witness.
            var current = new InventorySyncEgressRoster();
            if (!TryReadInventorySyncEgressRoster(pin, current) ||
                !SameInventorySyncEgressMembers(expected.Members, current.Members) ||
                !SameInventorySyncEgressPeers(expected.Recipients, current.Recipients) ||
                !TryReadInventorySyncLiveIdentity(
                    pin, out ulong localSteamId, out ulong ownerSteamId) ||
                localSteamId != pin.Session.LocalActorSteamId ||
                ownerSteamId != pin.Session.HostSteamId)
                return false;

            bool messageCurrent;
            try { messageCurrent = isCurrentAtDispatch(); }
            catch (Exception) { return false; }
            if (!messageCurrent)
                return false;

            // The producer witness may resume character handles or compare
            // object roots. Check the frozen transport/session/cohort once more
            // after it, then return with no callback-capable work remaining.
            return IsInventorySyncEgressPinCurrent(pin) &&
                pin.Role == (hostBroadcast
                    ? ActorOperationSessionRole.Host
                    : ActorOperationSessionRole.Client) &&
                (!hostBroadcast ||
                    pin.Session.LocalActorSteamId == pin.Session.HostSteamId) &&
                (hostBroadcast ||
                    (expected.Recipients.Count == 1 &&
                     expected.Recipients[0].m_SteamID == pin.Session.HostSteamId));
        }

        private bool IsInventorySyncEgressPinCurrent(InventorySyncEgressPin pin)
        {
            if (pin == null || pin.Manager == null || pin.Session == null ||
                pin.Online == null || pin.Lobby == null || pin.Reliable == null ||
                inventorySyncGuardedEgressInvalidated ||
                !ReferenceEquals(pin.Manager, this) ||
                !ReferenceEquals(_instance, pin.Manager) ||
                !ReferenceEquals(worldEntrySession, pin.Session) ||
                !ReferenceEquals(Reliable, pin.Reliable) ||
                !ReferenceEquals(OnlineCoopManager.Instance, pin.Online) ||
                !ReferenceEquals(SteamLobbyManager.Instance, pin.Lobby) ||
                !SteamManager.Initialized || !MainGame.game_started ||
                pin.Session.Role != pin.Role ||
                pin.Session.LobbyId == 0 || pin.Session.LocalActorSteamId == 0 ||
                pin.Session.HostSteamId == 0 ||
                pin.Session.LobbyId != pin.Lobby.CurrentLobbyID.m_SteamID ||
                !pin.Lobby.IsInLobby ||
                pin.Lobby.IsHost != (pin.Role == ActorOperationSessionRole.Host) ||
                !pin.Online.IsOnlineCoopEnabled ||
                pin.Online.IsHost != (pin.Role == ActorOperationSessionRole.Host) ||
                !ActorOperationSession.TryGetCurrent(
                    pin.Session.LobbyId,
                    pin.Session.LocalActorSteamId,
                    pin.Session.HostSteamId,
                    out ActorOperationSessionBinding current,
                    out _) ||
                !ReferenceEquals(current, pin.Session) ||
                !IsStateReceiverSessionBound(pin.Session) ||
                !pin.Reliable.TryGetLocalSession(out CSteamID transportLobby,
                    out ulong transportNonce) ||
                transportLobby.m_SteamID != pin.Session.LobbyId ||
                transportNonce == 0)
                return false;

            if (pin.Role == ActorOperationSessionRole.Host)
            {
                if (pin.RequiredRecipientSteamId != 0 &&
                    pin.ExpectedRecipients != null &&
                    !ContainsInventorySyncRecipient(
                        pin.ExpectedRecipients, pin.RequiredRecipientSteamId))
                    return false;
                if (pin.ExpectedRecipients != null)
                {
                    foreach (CSteamID recipient in pin.ExpectedRecipients)
                    {
                        if (recipient == CSteamID.Nil ||
                            IsPeerReleased(recipient) ||
                            !HasCompletedLobbyPeerAdmission(recipient) ||
                            !pin.Lobby.HasCachedPeerCompatibility(recipient.m_SteamID))
                            return false;
                    }
                }
            }
            else if (pin.ExpectedRecipients != null &&
                (pin.ExpectedRecipients.Count != 1 ||
                 pin.ExpectedRecipients[0].m_SteamID != pin.Session.HostSteamId ||
                 IsPeerReleased(pin.ExpectedRecipients[0]) ||
                 !HasCompletedLobbyPeerAdmission(pin.ExpectedRecipients[0]) ||
                 !pin.Lobby.HasCachedPeerCompatibility(pin.Session.HostSteamId)))
                return false;
            return true;
        }

        private bool TryReadInventorySyncLiveIdentity(
            InventorySyncEgressPin pin,
            out ulong localSteamId,
            out ulong ownerSteamId)
        {
            localSteamId = 0;
            ownerSteamId = 0;
            if (pin == null || !IsInventorySyncEgressPinCurrent(pin))
                return false;

            CSteamID local = SteamUser.GetSteamID();
            if (!IsInventorySyncEgressPinCurrent(pin) || local == CSteamID.Nil)
                return false;
            CSteamID owner = pin.Lobby.GetLobbyOwner();
            if (!IsInventorySyncEgressPinCurrent(pin) || owner == CSteamID.Nil)
                return false;
            CSteamID confirmedOwner = pin.Lobby.GetLobbyOwner();
            if (!IsInventorySyncEgressPinCurrent(pin) || confirmedOwner != owner)
                return false;
            // Owner reads can re-enter account/lobby callbacks. Confirm the
            // authenticated account after them, then use only passive checks
            // until the caller's final producer predicate and queue commit.
            CSteamID confirmedLocal = SteamUser.GetSteamID();
            if (!IsInventorySyncEgressPinCurrent(pin) || confirmedLocal != local ||
                confirmedLocal == CSteamID.Nil ||
                !IsInventorySyncEgressPinCurrent(pin))
                return false;

            localSteamId = confirmedLocal.m_SteamID;
            ownerSteamId = owner.m_SteamID;
            return true;
        }

        private static byte[] CreateInventorySyncFrame(byte[] frozenPayload)
        {
            if (frozenPayload == null || frozenPayload.Length == 0)
                return null;
            using (var writer = new MsgWriter(Op.InventorySync,
                frozenPayload.Length + 5))
            {
                writer.WriteBytes(frozenPayload);
                return writer.ToArray();
            }
        }

        private static bool TryFreezeInventorySyncPayload(
            byte[] payload,
            ActorOperationSessionBinding session,
            bool hostBroadcast,
            bool hostPeerSend,
            out byte[] frozen,
            out ulong requiredRecipientSteamId)
        {
            frozen = null;
            requiredRecipientSteamId = 0;
            if (payload == null || session == null || payload.Length == 0 ||
                payload.Length > InventorySnapshotV2Codec.MaxFrameBytes)
                return false;

            byte[] candidate = (byte[])payload.Clone();
            if (InventorySnapshotV2Codec.TryDecode(candidate,
                    out InventorySnapshotV2Codec.Snapshot snapshot))
            {
                if (snapshot.OriginSteamId != session.LocalActorSteamId ||
                    session.Role != (hostBroadcast || hostPeerSend
                        ? ActorOperationSessionRole.Host
                        : ActorOperationSessionRole.Client))
                    return false;
                frozen = candidate;
                return true;
            }

            if (!InventoryOperationV3Codec.TryDecode(candidate,
                    out byte subtype, out object record) || record == null)
                return false;

            if (hostPeerSend)
            {
                if (session.Role != ActorOperationSessionRole.Host ||
                    (subtype != InventoryOperationV3Codec.PersonalUseDecisionSubtype &&
                     subtype != InventoryOperationV3Codec.PersonalInventoryCheckpointAckSubtype))
                    return false;
            }
            else if (hostBroadcast)
            {
                if (session.Role != ActorOperationSessionRole.Host ||
                    subtype != InventoryOperationV3Codec.ChestMoveResultSubtype ||
                    !(record is InventoryOperationV3Codec.ChestMoveResult result))
                    return false;

                bool isCanonicalCampaignState = result.TargetSteamId == 0 &&
                    result.OperationId == 0 && result.Accepted &&
                    result.Revision != 0 && result.HasEntry &&
                    !result.EntryIsLocalPlayerInventory &&
                    string.IsNullOrEmpty(result.Reason);
                bool isAddressedOperationResult = result.TargetSteamId != 0 &&
                    result.TargetSteamId != session.LocalActorSteamId &&
                    result.OperationId != 0;
                if (!isCanonicalCampaignState && !isAddressedOperationResult)
                    return false;
                requiredRecipientSteamId = isAddressedOperationResult
                    ? result.TargetSteamId
                    : 0;
            }
            else if (session.Role != ActorOperationSessionRole.Client ||
                (subtype != InventoryOperationV3Codec.ChestMoveRequestSubtype &&
                 subtype != InventoryOperationV3Codec.NestedChestDepositRequestSubtype &&
                 subtype != InventoryOperationV3Codec.PersonalUseRequestSubtype &&
                 subtype != InventoryOperationV3Codec.PersonalInventoryCheckpointSubtype &&
                 subtype != InventoryOperationV3Codec.PersonalInventoryCheckpointAckSubtype &&
                 subtype != InventoryOperationV3Codec.ChestMoveResultAckSubtype))
                return false;

            frozen = candidate;
            return true;
        }

        private static bool ContainsInventorySyncRecipient(
            IList<CSteamID> recipients,
            ulong steamId)
        {
            if (recipients == null || steamId == 0)
                return false;
            for (int index = 0; index < recipients.Count; index++)
                if (recipients[index].m_SteamID == steamId)
                    return true;
            return false;
        }

        private static bool SameInventorySyncEgressMembers(
            IList<ulong> expected,
            IList<ulong> current)
        {
            if (expected == null || current == null ||
                expected.Count != current.Count)
                return false;
            for (int index = 0; index < expected.Count; index++)
                if (expected[index] != current[index])
                    return false;
            return true;
        }

        private static bool SameInventorySyncEgressPeers(
            IList<CSteamID> expected,
            IList<CSteamID> current)
        {
            if (expected == null || current == null ||
                expected.Count != current.Count)
                return false;
            for (int index = 0; index < expected.Count; index++)
                if (expected[index] != current[index])
                    return false;
            return true;
        }
    }
}
